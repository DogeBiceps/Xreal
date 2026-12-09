using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Unity.XR.XREAL;

/// <summary>
/// Camera window in the glasses.
///
/// The glasses' own RGB camera (XREAL Eye) always runs, because EyeHandTracker uses it for hand
/// gestures, even when its image isn't shown. The window can show:
///  - Glasses: the XREAL Eye image (for debugging hand tracking)
///  - Heracles: the OpenMV camera (a unit of its own, not wired to the robot). The OpenMV H7 sends JPEGs to the ATOM Matrix, which serves them as an
///             MJPEG stream on its own Wi-Fi ("OpenMV-Cam", http://192.168.4.1/). Connect the phone to
///             that Wi-Fi. The stream is only started the first time the Heracles camera is shown.
///  - Off:     no window; hand tracking keeps working
///
/// Voice: "camera glasses", "camera heracles", "camera off", "camera on", "switch camera" (glasses ⇄ heracles).
/// The RawImage must use the YUV material from XREAL's "Camera Features" sample (for the Eye image).
/// </summary>
public class EyeCameraFeed : MonoBehaviour
{
    public enum View { Glasses, Heracles, Off }

    [Tooltip("What the camera window shows at startup")]
    [SerializeField] private View startView = View.Glasses;

    [Tooltip("RawImage the camera image is drawn on (with the YUV material for the XREAL Eye)")]
    [SerializeField] private RawImage display;

    [Tooltip("Width of the display in canvas units; height follows the camera's aspect ratio")]
    [SerializeField] private float displayWidth = 1600f;

    [Tooltip("Enable if the glasses' camera image appears upside down")]
    [SerializeField] private bool flipVertically = false;

    [Header("Heracles camera (OpenMV via the ATOM Matrix)")]
    [Tooltip("The ATOM's MJPEG stream. In AP mode the ATOM is always 192.168.4.1.")]
    [SerializeField] private string openMVUrl = "http://192.168.4.1/";

    [Tooltip("Show a status line on the window while the Heracles camera sends no frames")]
    [SerializeField] private bool showStreamStatus = true;

    // Glasses camera (XREAL Eye)
    private XREALRGBCameraTexture rgbCamera;
    private Material yuvMaterial;
    private bool eyeSizeKnown;

    // Heracles camera (OpenMV)
    private MjpegStreamClient stream;
    private Texture2D heraclesTexture;
    private TMP_Text statusText;
    private float lastHeraclesFrameTime = -100f;
    private float nextWifiBind;

    private View view;
    private View lastShownView = View.Glasses; // what "camera on" brings back
    private View viewBeforeDebug = View.Off;   // what "testing off" brings back
    private VoiceCommands voice;

    /// <summary>What the camera window shows now.</summary>
    public View CurrentView => view;

    /// <summary>
    /// True when the glasses' camera image is actually visible (hand landmarks line up with it).
    /// The glasses' camera is a debug view: it's only shown after "testing on".
    /// </summary>
    public bool ShowsGlassesCamera => view == View.Glasses && DebugVisible;

    /// <summary>
    /// True when the camera window is actually visible: the Heracles camera, or the glasses' camera
    /// in testing mode. False when it's off, or set to the glasses' camera outside testing mode.
    /// </summary>
    public bool IsWindowVisible => view == View.Heracles || ShowsGlassesCamera;

    private bool DebugVisible => voice != null && voice.DebugVisible;

    /// <summary>Latest Y, U, V plane textures from the XREAL Eye (null until the camera delivers frames).</summary>
    public Texture2D[] CurrentYuv { get; private set; }

    /// <summary>XREAL Eye resolution (zero until known). Used by hand tracking.</summary>
    public Vector2Int Resolution { get; private set; }

    /// <summary>Latest frame from the Heracles camera (null until one arrives).</summary>
    public Texture2D HeraclesFrame { get; private set; }

    /// <summary>Heracles camera resolution (zero until known).</summary>
    public Vector2Int HeraclesResolution { get; private set; }

    /// <summary>The RawImage the camera image is drawn on.</summary>
    public RawImage Display => display;

    /// <summary>True if the glasses' camera image is drawn upside down via uvRect.</summary>
    public bool FlippedVertically => flipVertically;

    /// <summary>Heracles camera stream state, e.g. "connected"; empty until the Heracles camera is first shown.</summary>
    public string StreamStatus => stream != null ? stream.Status : "";

    private void Start()
    {
        // Instance the material so the sample's asset isn't modified at runtime
        yuvMaterial = new Material(display.material);

        rgbCamera = XREALRGBCameraTexture.CreateSingleton();
        rgbCamera.StartCapture();

        voice = FindAnyObjectByType<VoiceCommands>();
        if (voice != null)
        {
            voice.AddCommands("camera glasses", "camera heracles", "camera off", "camera on", "switch camera");
            voice.OnCommand += OnVoiceCommand;
        }

        SetView(startView);
    }

    private void Update()
    {
        UpdateGlassesCamera();
        if (stream != null) UpdateHeraclesCamera();
    }

    private void OnApplicationPause(bool paused)
    {
        if (rgbCamera == null) return;
        if (paused) rgbCamera.StopCapture();
        else rgbCamera.StartCapture();
    }

    private void OnDestroy()
    {
        if (voice != null) voice.OnCommand -= OnVoiceCommand;
        if (rgbCamera != null) rgbCamera.StopCapture();
        if (yuvMaterial != null) Destroy(yuvMaterial);
        stream?.Dispose();
        if (heraclesTexture != null) Destroy(heraclesTexture);
    }

    // ---------------------------------------------------------------- switching

    /// <summary>Shows the glasses' camera, the Heracles camera, or nothing. Hand tracking keeps running.</summary>
    public void SetView(View newView)
    {
        view = newView;
        if (view != View.Off) lastShownView = view;
        UpdateVisibility();

        if (view == View.Glasses)
        {
            display.material = yuvMaterial;
            display.uvRect = flipVertically ? new Rect(0, 1, 1, -1) : new Rect(0, 0, 1, 1);
            if (CurrentYuv != null) display.texture = CurrentYuv[0];
            if (Resolution.x > 0) SetDisplaySize(Resolution);
        }
        else if (view == View.Heracles)
        {
            StartHeraclesCamera();
            display.material = null; // JPEG is plain RGB: default UI material
            display.uvRect = new Rect(0, 0, 1, 1);
            display.texture = heraclesTexture;
            if (HeraclesResolution.x > 0) SetDisplaySize(HeraclesResolution);
        }

        if (statusText != null) statusText.text = "";
        Debug.Log("[EyeCameraFeed] Camera window: " + view);
    }

    // The glasses' camera only shows in debug view; the Heracles camera always shows.
    // The glasses' camera keeps running either way, for hand tracking.
    private void UpdateVisibility()
    {
        bool visible = IsWindowVisible;
        if (display.gameObject.activeSelf != visible) display.gameObject.SetActive(visible);
    }

    private void OnVoiceCommand(string command)
    {
        switch (command)
        {
            case "testing on":
                // Debug view = the glasses' point of view, whatever the window showed before
                if (view != View.Glasses) viewBeforeDebug = view;
                SetView(View.Glasses);
                break;
            case "testing off":
                // Back to what was shown before "testing on" (the glasses' camera is hidden outside debug anyway)
                if (view == View.Glasses) SetView(viewBeforeDebug);
                else UpdateVisibility();
                break;
            case "camera glasses": SetView(View.Glasses); break;
            case "camera heracles": SetView(View.Heracles); break;
            case "camera off": SetView(View.Off); break;
            case "camera on":
                // Outside debug the only camera that can be seen is Heracles' (Wi-Fi) camera, so show that.
                // In debug: the view that was shown before "camera off".
                SetView(DebugVisible ? lastShownView : View.Heracles);
                break;
            case "switch camera": SetView(view == View.Glasses ? View.Heracles : View.Glasses); break;
        }
    }

    // ---------------------------------------------------------------- glasses camera (XREAL Eye)

    // Poll in Update so textures are always assigned on the main thread
    private void UpdateGlassesCamera()
    {
        if (rgbCamera == null) return;

        Texture2D[] yuv = rgbCamera.GetYUVFormatTextures();
        if (yuv == null || yuv.Length < 3 || yuv[0] == null) return;

        CurrentYuv = yuv;
        yuvMaterial.SetTexture("_UTex", yuv[1]);
        yuvMaterial.SetTexture("_VTex", yuv[2]);
        if (view == View.Glasses) display.texture = yuv[0];

        if (!eyeSizeKnown)
        {
            Vector2Int res = rgbCamera.GetResolution();
            if (res.x > 0 && res.y > 0)
            {
                Resolution = res;
                eyeSizeKnown = true;
                if (view == View.Glasses) SetDisplaySize(res);
                Debug.Log($"[EyeCameraFeed] XREAL Eye resolution: {res.x}x{res.y}");
            }
        }
    }

    // ---------------------------------------------------------------- Heracles camera (OpenMV)

    private void StartHeraclesCamera()
    {
        if (stream != null) return;

        // Black until the first frame (black is see-through on the glasses)
        heraclesTexture = new Texture2D(2, 2, TextureFormat.RGB24, false) { name = "Heracles camera frame" };
        heraclesTexture.SetPixels32(new Color32[4]);
        heraclesTexture.Apply();

        if (showStreamStatus) statusText = CreateStatusText();

        BindToWifi();
        stream = new MjpegStreamClient(openMVUrl, Debug.Log);
    }

    private void UpdateHeraclesCamera()
    {
        if (stream.TryTakeFrame(out var jpeg) && heraclesTexture.LoadImage(jpeg))
        {
            HeraclesFrame = heraclesTexture;
            lastHeraclesFrameTime = Time.unscaledTime;
            var res = new Vector2Int(heraclesTexture.width, heraclesTexture.height);
            if (res != HeraclesResolution)
            {
                HeraclesResolution = res;
                if (view == View.Heracles) SetDisplaySize(res);
                Debug.Log($"[EyeCameraFeed] Heracles camera resolution: {res.x}x{res.y}");
            }
        }

        // While nothing arrives, make sure the app talks over the ATOM's Wi-Fi (see BindToWifi)
        if (!stream.IsConnected && Time.unscaledTime >= nextWifiBind)
        {
            nextWifiBind = Time.unscaledTime + 2f;
            BindToWifi();
        }

        if (statusText != null)
        {
            bool waiting = view == View.Heracles && Time.unscaledTime - lastHeraclesFrameTime > 1f;
            string text = waiting ? "Heracles camera: " + stream.Status : "";
            if (statusText.text != text) statusText.text = text;
        }
    }

    private TMP_Text CreateStatusText()
    {
        var go = new GameObject("Heracles camera status", typeof(RectTransform)) { layer = display.gameObject.layer };
        var rect = (RectTransform)go.transform;
        rect.SetParent(display.rectTransform, false);
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = Vector2.one;
        rect.offsetMin = rect.offsetMax = Vector2.zero;

        var text = go.AddComponent<TextMeshProUGUI>();
        text.fontSize = 60;
        text.alignment = TextAlignmentOptions.Center;
        text.color = new Color(1f, 1f, 1f, 0.8f);
        text.raycastTarget = false;
        return text;
    }

    /// <summary>
    /// The ATOM's Wi-Fi ("OpenMV-Cam") has no internet. Android then does not use it as the default
    /// network for apps, so 192.168.4.1 can't be reached even though the phone is connected.
    /// Binding the app to the Wi-Fi network fixes that. Only this app is affected; speech
    /// recognition runs in Google's own process and keeps working.
    /// </summary>
    private static void BindToWifi()
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        try
        {
            using (var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
            using (var activity = player.GetStatic<AndroidJavaObject>("currentActivity"))
            using (var cm = activity.Call<AndroidJavaObject>("getSystemService", "connectivity"))
            {
                const int TransportWifi = 1; // NetworkCapabilities.TRANSPORT_WIFI
                var networks = cm.Call<AndroidJavaObject[]>("getAllNetworks");
                if (networks == null) return;
                foreach (var network in networks)
                {
                    using (var caps = cm.Call<AndroidJavaObject>("getNetworkCapabilities", network))
                    {
                        if (caps == null || !caps.Call<bool>("hasTransport", TransportWifi)) continue;
                    }
                    using (var bound = cm.Call<AndroidJavaObject>("getBoundNetworkForProcess"))
                    {
                        if (bound != null && bound.Call<bool>("equals", network)) return; // already bound
                    }
                    bool ok = cm.Call<bool>("bindProcessToNetwork", network);
                    Debug.Log(ok ? "[OpenMV] App now uses the Wi-Fi network (for 192.168.4.1)."
                                 : "[OpenMV] Couldn't bind the app to the Wi-Fi network.");
                    return;
                }
                Debug.Log("[OpenMV] No Wi-Fi network. Connect the phone to the ATOM's Wi-Fi (\"OpenMV-Cam\").");
            }
        }
        catch (System.Exception e)
        {
            Debug.LogWarning("[OpenMV] Wi-Fi binding failed: " + e.Message);
        }
#endif
    }

    // ---------------------------------------------------------------- shared

    private void SetDisplaySize(Vector2Int res)
    {
        if (res.x <= 0 || res.y <= 0) return;
        display.rectTransform.sizeDelta = new Vector2(displayWidth, displayWidth * res.y / res.x);
    }
}
