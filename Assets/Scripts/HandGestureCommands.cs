using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Hand gestures for Heracles, seen by the glasses' own camera:
///   open hand moved up   → Heracles stands up ("&lt;S&gt;")
///   open hand moved down → Heracles sits down ("&lt;D&gt;")
///
/// Works whether the camera window shows the glasses' camera, the Heracles camera (OpenMV) or nothing.
/// "hand off" (voice) switches hand tracking, and with it these gestures, off.
/// Created automatically if not in the scene.
/// </summary>
public class HandGestureCommands : MonoBehaviour
{
    [Tooltip("How far the hand must move, as a fraction of the camera image height")]
    [SerializeField, Range(0.05f, 0.8f)] private float minDistance = 0.25f;

    [Tooltip("The movement must happen within this time (seconds)")]
    [SerializeField] private float maxSeconds = 0.7f;

    [Tooltip("The movement must be mostly vertical: sideways movement may be at most this fraction of the vertical")]
    [SerializeField, Range(0.1f, 1.5f)] private float maxSideways = 0.7f;

    [Tooltip("Ignore new gestures for this long after one (seconds)")]
    [SerializeField] private float cooldownSeconds = 1.5f;

    [Tooltip("Only count an open hand (fingers stretched), so moving a fist or a relaxed hand doesn't trigger")]
    [SerializeField] private bool requireOpenHand = true;

    [Header("Sources (found automatically when empty)")]
    [SerializeField] private EyeHandTracker hands;
    [SerializeField] private EyeCameraFeed feed;
    [SerializeField] private HeraclesBluetooth robot;
    [SerializeField] private VoiceCommands voice;

    private readonly List<(float time, Vector2 palm)> track = new List<(float, Vector2)>();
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
        bool usable = hands != null && hands.isActiveAndEnabled && hands.HandDetected && !hands.IsPinching
                      && (!requireOpenHand || hands.IsHandOpen) && Time.time >= cooldownUntil;
        if (!usable)
        {
            track.Clear();
            return;
        }

        float now = Time.time;
        Vector2 palm = PalmCenter();
        if (track.Count == 0 || track[track.Count - 1].palm != palm) track.Add((now, palm)); // new results only
        while (track.Count > 0 && now - track[0].time > maxSeconds) track.RemoveAt(0);

        // Landmarks are in camera-image units (0..1, y up). Scale x so sideways movement compares fairly.
        float aspect = feed != null && feed.Resolution.y > 0 ? (float)feed.Resolution.x / feed.Resolution.y : 16f / 9f;
        foreach (var (_, from) in track)
        {
            float dy = palm.y - from.y;
            float dx = Mathf.Abs(palm.x - from.x) * aspect;
            if (Mathf.Abs(dy) < minDistance || dx > maxSideways * Mathf.Abs(dy)) continue;
            Trigger(dy > 0f);
            return;
        }
    }

    private Vector2 PalmCenter()
    {
        // Wrist and the base of each finger
        var l = hands.Landmarks;
        Vector3 sum = l[0] + l[5] + l[9] + l[13] + l[17];
        return new Vector2(sum.x, sum.y) / 5f;
    }

    private void Trigger(bool up)
    {
        cooldownUntil = Time.time + cooldownSeconds;
        track.Clear();
        Debug.Log($"[HandGestures] Hand moved {(up ? "up: stand" : "down: sit")}");

        if (voice != null) voice.Flash(up ? "HAND ▲ UP" : "HAND ▼ SIT");
        if (robot == null) return;
        if (up) robot.StandUp();
        else robot.SitDown();
    }
}
