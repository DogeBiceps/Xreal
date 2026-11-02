using UnityEngine;

/// <summary>
/// Hand gestures for Heracles, seen by the glasses' own camera:
///   thumbs up   → Heracles stands up ("&lt;S&gt;")
///   thumbs down → Heracles sits down ("&lt;D&gt;")
///
/// The pose must be held briefly to count, and fires once per pose: lower the hand (or change
/// the gesture) before the same command can fire again.
/// Works whether the camera window shows the glasses' camera, the Heracles camera (OpenMV) or nothing.
/// "hand off" (voice) switches hand tracking, and with it these gestures, off.
/// Created automatically if not in the scene.
/// </summary>
public class HandGestureCommands : MonoBehaviour
{
    private enum Thumb { None, Up, Down }

    [Tooltip("How long the thumbs up / down must be held before it counts (seconds)")]
    [SerializeField] private float holdSeconds = 0.35f;

    [Tooltip("Ignore new gestures for this long after one (seconds)")]
    [SerializeField] private float cooldownSeconds = 1.5f;

    [Tooltip("How vertical the thumb must point: its up/down length must be at least this many times its sideways length")]
    [SerializeField, Range(0.5f, 4f)] private float thumbVerticality = 1.5f;

    [Tooltip("How far the thumb must stick out, relative to the hand size (wrist to middle-finger base)")]
    [SerializeField, Range(0.2f, 1.5f)] private float minThumbLength = 0.5f;

    [Header("Sources (found automatically when empty)")]
    [SerializeField] private EyeHandTracker hands;
    [SerializeField] private EyeCameraFeed feed;
    [SerializeField] private HeraclesBluetooth robot;
    [SerializeField] private VoiceCommands voice;

    private Thumb holding = Thumb.None;   // pose currently seen
    private float holdingSince;
    private Thumb lastFired = Thumb.None; // must change before the same command fires again
    private float cooldownUntil;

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

    private void Update()
    {
        bool tracking = hands != null && hands.isActiveAndEnabled && hands.HandDetected;
        Thumb pose = tracking ? DetectThumb() : Thumb.None;

        if (pose != holding)
        {
            holding = pose;
            holdingSince = Time.time;
        }
        if (pose != lastFired) lastFired = Thumb.None; // pose released or changed: allow firing again

        if (pose == Thumb.None || pose == lastFired) return;
        if (Time.time - holdingSince < holdSeconds || Time.time < cooldownUntil) return;

        lastFired = pose;
        cooldownUntil = Time.time + cooldownSeconds;
        Trigger(pose == Thumb.Up);
    }

    /// <summary>
    /// Thumbs up / down: the four fingers are curled into the palm, and the thumb sticks out
    /// clearly up or down, with its tip above (or below) every other point of the hand.
    /// Landmarks are in camera-image units (0..1, y up).
    /// </summary>
    private Thumb DetectThumb()
    {
        var l = hands.Landmarks;
        float aspect = feed != null && feed.Resolution.y > 0 ? (float)feed.Resolution.x / feed.Resolution.y : 16f / 9f;

        float handSize = Dist(l[0], l[9], aspect);
        if (handSize < 1e-4f) return Thumb.None;

        // Fingers curled: each fingertip is closer to the wrist than its middle joint
        for (int tip = 8; tip <= 20; tip += 4)
            if (Dist(l[0], l[tip], aspect) > Dist(l[0], l[tip - 2], aspect)) return Thumb.None;

        // Thumb sticks out: from its base joint (2) to its tip (4), long and mostly vertical
        float dx = (l[4].x - l[2].x) * aspect;
        float dy = l[4].y - l[2].y;
        if (Mathf.Sqrt(dx * dx + dy * dy) < minThumbLength * handSize) return Thumb.None;
        if (Mathf.Abs(dy) < thumbVerticality * Mathf.Abs(dx)) return Thumb.None;

        // Thumb tip is the highest (thumbs up) or lowest (thumbs down) point of the hand
        bool highest = true, lowest = true;
        for (int i = 0; i < EyeHandTracker.LandmarkCount; i++)
        {
            if (i == 3 || i == 4) continue;
            if (l[i].y >= l[4].y) highest = false;
            if (l[i].y <= l[4].y) lowest = false;
        }
        if (dy > 0f && highest) return Thumb.Up;
        if (dy < 0f && lowest) return Thumb.Down;
        return Thumb.None;
    }

    private static float Dist(Vector3 a, Vector3 b, float aspect)
    {
        float dx = (a.x - b.x) * aspect, dy = a.y - b.y;
        return Mathf.Sqrt(dx * dx + dy * dy);
    }

    private void Trigger(bool up)
    {
        Debug.Log($"[HandGestures] Thumbs {(up ? "up: stand" : "down: sit")}");

        if (voice != null) voice.Flash(up ? "THUMB ▲ UP" : "THUMB ▼ SIT");
        if (robot == null) return;
        if (up) robot.StandUp();
        else robot.SitDown();
    }
}
