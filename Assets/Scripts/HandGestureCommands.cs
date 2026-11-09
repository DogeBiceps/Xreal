using UnityEngine;
using Unity.XR.XREAL;

/// <summary>
/// Hand gestures for Heracles, seen by the glasses' own camera:
///   thumbs up                     → stand up      ("&lt;S&gt;")
///   thumbs down                   → sit down      ("&lt;D&gt;")
///   peace sign (index + middle)   → walk forward  ("&lt;W&gt;")
///   open palm, fingers up ("stop")→ stop walking  ("&lt;X&gt;")
/// Plus the glasses' button: a click sends stop ("&lt;X&gt;").
///
/// A gesture must be held briefly to count, and fires once per pose: lower the hand (or change
/// the gesture) before the same command can fire again.
/// Works whether the camera window shows the glasses' camera, the Heracles camera (OpenMV) or nothing.
/// "hand off" (voice) switches hand tracking, and with it these gestures, off. The glasses' button
/// keeps working.
/// Created automatically if not in the scene.
/// </summary>
public class HandGestureCommands : MonoBehaviour
{
    private enum Gesture { None, ThumbsUp, ThumbsDown, Peace, Palm }

    [Tooltip("How long a gesture must be held before it counts (seconds)")]
    [SerializeField] private float holdSeconds = 0.35f;

    [Tooltip("Ignore new gestures for this long after one (seconds). Stop is never delayed by this.")]
    [SerializeField] private float cooldownSeconds = 1.5f;

    [Header("Thumbs up / down")]
    [Tooltip("How vertical the thumb must point: its up/down length must be at least this many times its sideways length")]
    [SerializeField, Range(0.5f, 4f)] private float thumbVerticality = 1.5f;

    [Tooltip("How far the thumb must stick out, relative to the hand size (wrist to middle-finger base)")]
    [SerializeField, Range(0.2f, 1.5f)] private float minThumbLength = 0.5f;

    [Header("Peace sign / open palm")]
    [Tooltip("How far apart the index and middle fingertips must be for a peace sign, relative to the hand size")]
    [SerializeField, Range(0.1f, 1f)] private float minPeaceSpread = 0.3f;

    [Tooltip("For the stop palm, the fingers must point up: middle fingertip above the wrist by this much (relative to hand size)")]
    [SerializeField, Range(0f, 2f)] private float minPalmUprightness = 0.8f;

    [Header("Glasses button → stop")]
    [SerializeField] private bool glassesButtonStops = true;
    [Tooltip("Which button sends stop. ALL_KEY = any button.")]
    [SerializeField] private XREALKeyType stopKey = XREALKeyType.ALL_KEY;
    [SerializeField] private XREALClickType stopClick = XREALClickType.CLICK;
    [Tooltip("Log every glasses button press, to see which buttons reach the app")]
    [SerializeField] private bool logGlassesButtons = true;

    [Header("Sources (found automatically when empty)")]
    [SerializeField] private EyeHandTracker hands;
    [SerializeField] private EyeCameraFeed feed;
    [SerializeField] private HeraclesBluetooth robot;
    [SerializeField] private VoiceCommands voice;

    private Gesture holding = Gesture.None;   // pose currently seen
    private float holdingSince;
    private Gesture lastFired = Gesture.None; // must change before the same command fires again
    private float cooldownUntil;
    private volatile bool buttonStopPending;  // set by the button callback, handled on the main thread

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        if (FindAnyObjectByType<HandGestureCommands>() != null) return;
        new GameObject("HandGestureCommands").AddComponent<HandGestureCommands>();
    }

    private void Start()
    {
        if (hands == null) hands = FindAnyObjectByType<EyeHandTracker>();
        if (feed == null) feed = FindAnyObjectByType<EyeCameraFeed>();
        if (robot == null) robot = FindAnyObjectByType<HeraclesBluetooth>();
        if (voice == null) voice = FindAnyObjectByType<VoiceCommands>();
        if (hands == null) Debug.LogWarning("[HandGestures] No EyeHandTracker in the scene; gestures are off.");
    }

    private void OnEnable() => XREALCallbackHandler.OnXREALGlassesKeyClick += OnGlassesKeyClick;
    private void OnDisable() => XREALCallbackHandler.OnXREALGlassesKeyClick -= OnGlassesKeyClick;

    // May arrive on a native thread: only set a flag here
    private void OnGlassesKeyClick(XREALClickType click, XREALKeyType key)
    {
        if (logGlassesButtons) Debug.Log($"[HandGestures] Glasses button: {key} {click}");
        if (!glassesButtonStops || click != stopClick) return;
        if (stopKey != XREALKeyType.ALL_KEY && key != stopKey) return;
        buttonStopPending = true;
    }

    private void Update()
    {
        if (buttonStopPending)
        {
            buttonStopPending = false;
            Debug.Log("[HandGestures] Glasses button: stop");
            if (voice != null) voice.Flash("BUTTON ■ STOP");
            if (robot != null) robot.Stop();
        }

        bool tracking = hands != null && hands.isActiveAndEnabled && hands.HandDetected;
        Gesture pose = tracking ? Detect() : Gesture.None;

        if (pose != holding)
        {
            holding = pose;
            holdingSince = Time.time;
        }
        if (pose != lastFired) lastFired = Gesture.None; // pose released or changed: allow firing again

        if (pose == Gesture.None || pose == lastFired) return;
        if (Time.time - holdingSince < holdSeconds) return;
        if (pose != Gesture.Palm && Time.time < cooldownUntil) return; // stop always gets through

        lastFired = pose;
        cooldownUntil = Time.time + cooldownSeconds;
        Trigger(pose);
    }

    // ---------------------------------------------------------------- detection
    // Landmarks are in camera-image units (0..1, y up). Indices: 0 wrist, 1-4 thumb,
    // 5-8 index, 9-12 middle, 13-16 ring, 17-20 pinky (tip = last of each finger).

    private Gesture Detect()
    {
        var l = hands.Landmarks;
        float aspect = feed != null && feed.Resolution.y > 0 ? (float)feed.Resolution.x / feed.Resolution.y : 16f / 9f;
        float handSize = Dist(l[0], l[9], aspect);
        if (handSize < 1e-4f) return Gesture.None;

        bool index = Extended(l, 8, aspect), middle = Extended(l, 12, aspect);
        bool ring = Extended(l, 16, aspect), pinky = Extended(l, 20, aspect);
        bool indexCurled = Curled(l, 8, aspect), middleCurled = Curled(l, 12, aspect);
        bool ringCurled = Curled(l, 16, aspect), pinkyCurled = Curled(l, 20, aspect);

        // Thumbs up / down: all four fingers curled
        if (indexCurled && middleCurled && ringCurled && pinkyCurled)
            return DetectThumb(l, handSize, aspect);

        // Stop palm: all five fingers out, pointing up
        bool thumbOut = Dist(l[4], l[5], aspect) > 0.5f * handSize;
        if (index && middle && ring && pinky && thumbOut && l[12].y - l[0].y > minPalmUprightness * handSize)
            return Gesture.Palm;

        // Peace sign: index + middle out and spread into a V, ring + pinky curled
        if (index && middle && ringCurled && pinkyCurled && Dist(l[8], l[12], aspect) > minPeaceSpread * handSize)
            return Gesture.Peace;

        return Gesture.None;
    }

    // Thumb sticks out clearly up or down, with its tip the highest (or lowest) point of the hand
    private Gesture DetectThumb(Vector3[] l, float handSize, float aspect)
    {
        float dx = (l[4].x - l[2].x) * aspect;
        float dy = l[4].y - l[2].y;
        if (Mathf.Sqrt(dx * dx + dy * dy) < minThumbLength * handSize) return Gesture.None;
        if (Mathf.Abs(dy) < thumbVerticality * Mathf.Abs(dx)) return Gesture.None;

        bool highest = true, lowest = true;
        for (int i = 0; i < EyeHandTracker.LandmarkCount; i++)
        {
            if (i == 3 || i == 4) continue;
            if (l[i].y >= l[4].y) highest = false;
            if (l[i].y <= l[4].y) lowest = false;
        }
        if (dy > 0f && highest) return Gesture.ThumbsUp;
        if (dy < 0f && lowest) return Gesture.ThumbsDown;
        return Gesture.None;
    }

    // A finger is stretched when its tip is clearly farther from the wrist than its middle joint
    private static bool Extended(Vector3[] l, int tip, float aspect)
        => Dist(l[0], l[tip], aspect) > 1.1f * Dist(l[0], l[tip - 2], aspect);

    // A finger is curled when its tip is closer to the wrist than its middle joint
    private static bool Curled(Vector3[] l, int tip, float aspect)
        => Dist(l[0], l[tip], aspect) < Dist(l[0], l[tip - 2], aspect);

    private static float Dist(Vector3 a, Vector3 b, float aspect)
    {
        float dx = (a.x - b.x) * aspect, dy = a.y - b.y;
        return Mathf.Sqrt(dx * dx + dy * dy);
    }

    // ---------------------------------------------------------------- commands

    private void Trigger(Gesture gesture)
    {
        Debug.Log($"[HandGestures] {gesture}");
        switch (gesture)
        {
            case Gesture.ThumbsUp:
                if (voice != null) voice.Flash("THUMB ▲ UP");
                robot?.StandUp();
                break;
            case Gesture.ThumbsDown:
                if (voice != null) voice.Flash("THUMB ▼ SIT");
                robot?.SitDown();
                break;
            case Gesture.Peace:
                if (voice != null) voice.Flash("PEACE ► FORWARD");
                robot?.Walk();
                break;
            case Gesture.Palm:
                if (voice != null) voice.Flash("PALM ■ STOP");
                robot?.Stop();
                break;
        }
    }
}
