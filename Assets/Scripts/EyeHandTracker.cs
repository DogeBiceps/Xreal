using System;
using System.Collections;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.Rendering;

using MpImage = Mediapipe.Image;
using MpImageFormat = Mediapipe.ImageFormat;
using MpImageFrame = Mediapipe.ImageFrame;
using Mediapipe.Tasks.Vision.HandLandmarker;
using BaseOptions = Mediapipe.Tasks.Core.BaseOptions;
using RunningMode = Mediapipe.Tasks.Vision.Core.RunningMode;
using IResourceManager = Mediapipe.Unity.IResourceManager;
using StreamingAssetsResourceManager = Mediapipe.Unity.StreamingAssetsResourceManager;
using Debug = UnityEngine.Debug;

/// <summary>
/// Runs MediaPipe hand landmark detection on the glasses' own camera (XREAL Eye, via EyeCameraFeed).
/// It keeps running when the camera window shows the Heracles camera (OpenMV) or is switched off.
///
/// Pipeline: Eye YUV textures -> GPU conversion to RGB (small RenderTexture) ->
/// async readback -> MediaPipe HandLandmarker (LIVE_STREAM, CPU) -> 21 landmarks per hand.
///
/// Put this on the same object as EyeCameraFeed (or assign it). Requires
/// Assets/StreamingAssets/hand_landmarker.bytes and Assets/Resources/EyeYuvToRgb.shader.
/// </summary>
public class EyeHandTracker : MonoBehaviour
{
    public const int LandmarkCount = 21;

    [Header("Input")]
    [SerializeField] private EyeCameraFeed feed;
    [Tooltip("Width of the image sent to MediaPipe. MediaPipe downsizes internally anyway, so small is fine and faster.")]
    [SerializeField] private int inferenceWidth = 640;
    [Tooltip("Flip the image vertically before detection. Keep on unless detection is poor (hand seen upside down).")]
    [SerializeField] private bool flipInputVertically = true;

    [Header("Detection")]
    [SerializeField, Range(1, 2)] private int maxHands = 1;
    [SerializeField, Range(0f, 1f)] private float minHandDetectionConfidence = 0.5f;
    [SerializeField, Range(0f, 1f)] private float minHandPresenceConfidence = 0.5f;
    [SerializeField, Range(0f, 1f)] private float minTrackingConfidence = 0.5f;
    [SerializeField] private string modelFile = "hand_landmarker.bytes";

    [Header("Pinch (thumb tip to index tip, relative to hand size)")]
    [SerializeField] private float pinchStartRatio = 0.25f;
    [SerializeField] private float pinchEndRatio = 0.35f;
    public UnityEvent onPinchStart = new UnityEvent();
    public UnityEvent onPinchEnd = new UnityEvent();

    [Header("Debug view")]
    [SerializeField] private bool showDots = true;
    [SerializeField] private float dotSize = 18f;
    [SerializeField] private Color dotColor = new Color(0.2f, 1f, 0.4f);
    [SerializeField] private Color pinchColor = new Color(1f, 0.3f, 0.2f);
    [Tooltip("Only for debugging: mirror the dots vertically if they appear upside down relative to the hand.")]
    [SerializeField] private bool invertDotsVertically = false;

    // ---------- Public state (main thread) ----------

    /// <summary>True while hand tracking is running (MediaPipe started and this component enabled).</summary>
    public bool IsRunning => landmarker != null && isActiveAndEnabled;

    /// <summary>True while at least one hand is tracked.</summary>
    public bool HandDetected { get; private set; }
    /// <summary>True while the first hand is pinching.</summary>
    public bool IsPinching { get; private set; }
    /// <summary>True while the first hand is open (at least 3 of the 4 fingers stretched out).</summary>
    public bool IsHandOpen { get; private set; }
    /// <summary>
    /// Landmarks of the first hand in display UV space (0..1, origin bottom-left, matches the feed on screen).
    /// z is MediaPipe's relative depth (smaller = closer to the camera).
    /// </summary>
    public Vector3[] Landmarks { get; } = new Vector3[LandmarkCount];
    /// <summary>MediaPipe's handedness label for the first hand ("Left"/"Right"). MediaPipe assumes a mirrored selfie image, so for a world-facing camera this may be swapped.</summary>
    public string Handedness { get; private set; } = "";

    // ---------- Internals ----------

    private HandLandmarker landmarker;
    private Material yuvToRgb;
    private RenderTexture rgbTexture;
    private byte[] pixelBuffer;
    private bool readbackPending;
    private bool frameInFlight;
    private float frameSentTime;
    private readonly Stopwatch clock = new Stopwatch();
    private long lastTimestamp = -1;

    // Written by MediaPipe's thread, read on the main thread
    private readonly object resultLock = new object();
    private readonly Vector3[] pendingLandmarks = new Vector3[LandmarkCount];
    private bool pendingHasHand;
    private string pendingHandedness = "";
    private bool pendingNewResult;
    private volatile bool resultArrived;
    private float lastResultTime;

    private RectTransform[] dots;
    private UnityEngine.UI.Image[] dotImages;
    private VoiceCommands voice;

    // MediaPipe frees the pixel memory through this when it's done with a frame
    private static readonly MpImageFrame.Deleter FreePixelsDeleter = FreePixels;

    [AOT.MonoPInvokeCallback(typeof(MpImageFrame.Deleter))]
    private static void FreePixels(IntPtr ptr) => Marshal.FreeHGlobal(ptr);

    private IEnumerator Start()
    {
        // "hand off" / "hand on" voice commands switch tracking off / on
        voice = FindAnyObjectByType<VoiceCommands>();
        if (voice != null)
        {
            voice.AddCommands("hand on", "hand off");
            voice.OnCommand += OnVoiceCommand;
        }

        if (feed == null) feed = GetComponent<EyeCameraFeed>();
        if (feed == null)
        {
            Debug.LogError("[EyeHandTracker] No EyeCameraFeed assigned.");
            yield break;
        }

        var shader = Shader.Find("Hidden/EyeYuvToRgb");
        if (shader == null)
        {
            Debug.LogError("[EyeHandTracker] Shader 'Hidden/EyeYuvToRgb' not found. It must be in Assets/Resources.");
            yield break;
        }
        yuvToRgb = new Material(shader);

        // Copy the model out of StreamingAssets so MediaPipe can read it (needed on Android)
        IResourceManager resources = new StreamingAssetsResourceManager();
        yield return resources.PrepareAssetAsync(modelFile, modelFile, false);

        var options = new HandLandmarkerOptions(
            new BaseOptions(BaseOptions.Delegate.CPU, modelAssetPath: modelFile),
            runningMode: RunningMode.LIVE_STREAM,
            numHands: maxHands,
            minHandDetectionConfidence: minHandDetectionConfidence,
            minHandPresenceConfidence: minHandPresenceConfidence,
            minTrackingConfidence: minTrackingConfidence,
            resultCallback: OnHandResult);

        try
        {
            landmarker = HandLandmarker.CreateFromOptions(options);
        }
        catch (Exception e)
        {
            Debug.LogError($"[EyeHandTracker] Failed to create HandLandmarker: {e}");
            yield break;
        }

        clock.Start();
        if (showDots) CreateDots();
        Debug.Log("[EyeHandTracker] Hand landmarker ready.");
    }

    private void Update()
    {
        if (landmarker == null) return;

        TrySendFrame();
        ApplyLatestResult();
    }

    // ---------- Sending frames ----------

    private void TrySendFrame()
    {
        if (readbackPending) return;

        // Only one frame in flight. MediaPipe may silently drop frames, so time out after a bit.
        if (resultArrived) { frameInFlight = false; resultArrived = false; }
        if (frameInFlight && Time.unscaledTime - frameSentTime < 0.3f) return;

        // Always the glasses' camera (your own hand), whatever the camera window shows
        var yuv = feed.CurrentYuv;
        if (yuv == null || yuv[0] == null || yuv[1] == null || yuv[2] == null) return;

        EnsureRenderTexture(yuv[0]);

        yuvToRgb.SetTexture("_UTex", yuv[1]);
        yuvToRgb.SetTexture("_VTex", yuv[2]);
        yuvToRgb.SetFloat("_FlipY", flipInputVertically ? 1f : 0f);
        Graphics.Blit(yuv[0], rgbTexture, yuvToRgb);

        readbackPending = true;
        AsyncGPUReadback.Request(rgbTexture, 0, TextureFormat.RGBA32, OnReadback);
    }

    private void EnsureRenderTexture(Texture source)
    {
        var res = feed.Resolution;
        float aspect = (res.x > 0 && res.y > 0) ? (float)res.y / res.x : (float)source.height / source.width;
        int w = Mathf.Min(inferenceWidth, res.x > 0 ? res.x : source.width);
        int h = Mathf.Max(16, Mathf.RoundToInt(w * aspect));

        if (rgbTexture != null && rgbTexture.width == w && rgbTexture.height == h) return;

        if (rgbTexture != null) rgbTexture.Release();
        // Linear = no sRGB conversion on write, so the bytes are exactly what the shader outputs
        rgbTexture = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
        rgbTexture.Create();
        pixelBuffer = new byte[w * h * 4];
        Debug.Log($"[EyeHandTracker] Inference image: {w}x{h}");
    }

    private void OnReadback(AsyncGPUReadbackRequest request)
    {
        readbackPending = false;
        if (landmarker == null || request.hasError || rgbTexture == null) return;

        int w = rgbTexture.width, h = rgbTexture.height, size = w * h * 4;
        var data = request.GetData<byte>();
        if (data.Length < size || pixelBuffer == null || pixelBuffer.Length != size) return;

        // Hand MediaPipe its own copy; it frees it via FreePixelsDeleter when finished
        NativeArray<byte>.Copy(data, pixelBuffer, size);
        IntPtr pixels = Marshal.AllocHGlobal(size);
        Marshal.Copy(pixelBuffer, 0, pixels, size);

        long timestamp = clock.ElapsedMilliseconds;
        if (timestamp <= lastTimestamp) timestamp = lastTimestamp + 1; // must be strictly increasing
        lastTimestamp = timestamp;

        try
        {
            var image = new MpImage(MpImageFormat.Types.Format.Srgba, w, h, w * 4, pixels, FreePixelsDeleter);
            landmarker.DetectAsync(image, timestamp);
            frameInFlight = true;
            frameSentTime = Time.unscaledTime;
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[EyeHandTracker] DetectAsync failed: {e.Message}");
        }
    }

    // ---------- Receiving results (MediaPipe thread) ----------

    private void OnHandResult(HandLandmarkerResult result, MpImage image, long timestamp)
    {
        lock (resultLock)
        {
            pendingHasHand = result.handLandmarks != null && result.handLandmarks.Count > 0
                             && result.handLandmarks[0].landmarks != null
                             && result.handLandmarks[0].landmarks.Count >= LandmarkCount;

            if (pendingHasHand)
            {
                var lm = result.handLandmarks[0].landmarks;
                for (int i = 0; i < LandmarkCount; i++)
                    pendingLandmarks[i] = new Vector3(lm[i].x, lm[i].y, lm[i].z);

                pendingHandedness = "";
                if (result.handedness != null && result.handedness.Count > 0
                    && result.handedness[0].categories != null && result.handedness[0].categories.Count > 0)
                    pendingHandedness = result.handedness[0].categories[0].categoryName;
            }
            pendingNewResult = true;
        }
        resultArrived = true;
    }

    // ---------- Applying results (main thread) ----------

    private void ApplyLatestResult()
    {
        bool hasNew = false, hasHand = false;
        lock (resultLock)
        {
            if (pendingNewResult)
            {
                hasNew = true;
                hasHand = pendingHasHand;
                pendingNewResult = false;
                if (hasHand)
                {
                    for (int i = 0; i < LandmarkCount; i++)
                        Landmarks[i] = ToDisplayUv(pendingLandmarks[i]);
                    Handedness = pendingHandedness;
                }
            }
        }

        if (hasNew)
        {
            lastResultTime = Time.unscaledTime;
            HandDetected = hasHand;
            if (hasHand)
            {
                UpdatePinch();
                IsHandOpen = CheckHandOpen();
            }
        }
        else if (HandDetected && Time.unscaledTime - lastResultTime > 0.5f)
        {
            HandDetected = false; // results stopped coming
        }

        if (!HandDetected && IsPinching)
        {
            IsPinching = false;
            onPinchEnd.Invoke();
        }

        UpdateDots();
    }

    /// <summary>MediaPipe image coords (y from the top of the image it saw) -> UV on the displayed feed.</summary>
    private Vector3 ToDisplayUv(Vector3 lm)
    {
        // The image MediaPipe saw: row 0 = bottom row of the render texture.
        float sourceV = flipInputVertically ? 1f - lm.y : lm.y;
        float displayV = feed.FlippedVertically ? 1f - sourceV : sourceV;
        if (invertDotsVertically) displayV = 1f - displayV;
        return new Vector3(lm.x, displayV, lm.z);
    }

    private void UpdatePinch()
    {
        float aspect = feed.Resolution.x > 0 ? (float)feed.Resolution.x / feed.Resolution.y : 16f / 9f;
        float handSize = ScaledDistance(Landmarks[0], Landmarks[9], aspect);   // wrist -> middle finger base
        if (handSize < 1e-4f) return;
        float ratio = ScaledDistance(Landmarks[4], Landmarks[8], aspect) / handSize; // thumb tip -> index tip

        if (!IsPinching && ratio < pinchStartRatio)
        {
            IsPinching = true;
            Debug.Log("[EyeHandTracker] Pinch start");
            onPinchStart.Invoke();
        }
        else if (IsPinching && ratio > pinchEndRatio)
        {
            IsPinching = false;
            Debug.Log("[EyeHandTracker] Pinch end");
            onPinchEnd.Invoke();
        }
    }

    // A finger is stretched when its tip is clearly farther from the wrist than its middle joint
    private bool CheckHandOpen()
    {
        float aspect = feed.Resolution.x > 0 ? (float)feed.Resolution.x / feed.Resolution.y : 16f / 9f;
        int stretched = 0;
        for (int tip = 8; tip <= 20; tip += 4) // index, middle, ring, pinky tips; middle joint = tip - 2
            if (ScaledDistance(Landmarks[0], Landmarks[tip], aspect) > 1.1f * ScaledDistance(Landmarks[0], Landmarks[tip - 2], aspect))
                stretched++;
        return stretched >= 3;
    }

    private static float ScaledDistance(Vector3 a, Vector3 b, float aspect)
    {
        var d = new Vector2((a.x - b.x) * aspect, a.y - b.y);
        return d.magnitude;
    }

    // ---------- Debug dots ----------

    private void CreateDots()
    {
        var parent = feed.Display.rectTransform;
        dots = new RectTransform[LandmarkCount];
        dotImages = new UnityEngine.UI.Image[LandmarkCount];
        for (int i = 0; i < LandmarkCount; i++)
        {
            var go = new GameObject($"Landmark {i}", typeof(RectTransform), typeof(UnityEngine.UI.Image));
            var rt = go.GetComponent<RectTransform>();
            rt.SetParent(parent, false);
            rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.sizeDelta = Vector2.one * dotSize;
            var img = go.GetComponent<UnityEngine.UI.Image>();
            img.raycastTarget = false;
            img.color = dotColor;
            go.SetActive(false);
            dots[i] = rt;
            dotImages[i] = img;
        }
    }

    private void UpdateDots()
    {
        if (dots == null) return;
        var rect = feed.Display.rectTransform.rect;
        var color = IsPinching ? pinchColor : dotColor;
        for (int i = 0; i < LandmarkCount; i++)
        {
            // The dots only line up with the image when the window shows the glasses' camera
            bool visible = showDots && HandDetected && feed.ShowsGlassesCamera;
            if (dots[i].gameObject.activeSelf != visible) dots[i].gameObject.SetActive(visible);
            if (!visible) continue;
            var uv = Landmarks[i];
            dots[i].anchoredPosition = new Vector2((uv.x - 0.5f) * rect.width, (uv.y - 0.5f) * rect.height);
            // Fingertips slightly bigger
            bool tip = i == 4 || i == 8 || i == 12 || i == 16 || i == 20;
            dots[i].sizeDelta = Vector2.one * (tip ? dotSize * 1.5f : dotSize);
            dotImages[i].color = color;
        }
    }

    // ---------- On / off ----------

    private void OnVoiceCommand(string command)
    {
        if (command == "hand off" && enabled)
        {
            enabled = false;
            Debug.Log("[EyeHandTracker] Hand tracking off (voice).");
        }
        else if (command == "hand on" && !enabled)
        {
            enabled = true;
            Debug.Log("[EyeHandTracker] Hand tracking on (voice).");
        }
    }

    // Disabling stops Update, so no frames are sent. Clear the hand state so nothing keeps
    // looking like a tracked hand or a held pinch while tracking is off.
    private void OnDisable()
    {
        HandDetected = false;
        IsHandOpen = false;
        if (IsPinching)
        {
            IsPinching = false;
            onPinchEnd.Invoke();
        }
        if (dots == null) return;
        foreach (var dot in dots)
            if (dot != null) dot.gameObject.SetActive(false);
    }

    private void OnDestroy()
    {
        if (voice != null) voice.OnCommand -= OnVoiceCommand;
        try { landmarker?.Close(); } catch (Exception e) { Debug.LogWarning(e.Message); }
        landmarker = null;
        if (rgbTexture != null) rgbTexture.Release();
        if (yuvToRgb != null) Destroy(yuvToRgb);
    }
}
