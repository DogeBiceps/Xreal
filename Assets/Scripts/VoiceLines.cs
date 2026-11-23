using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Plays spoken confirmations (audio clips) for what the app does:
///   startup                    → "Hello sir"
///   Heracles stands / sits     → "Going Up" / "Going Down"   (from voice AND hand gestures)
///   "mic on" / "mic off"       → "Mic On" / "Mic Off"
///   "hand on" / "hand off"     → "Hands on" / "Hands off"
///   "camera on" / "camera off" → "Camera on" / "Camera Off"
///   "sound on" / "sound off"   → "Sound On" / "Sound Off"   (also switches app sound on / off)
///   Heracles walks / stops     → "Going Forward" / "Stopping"  (voice "go forward" / "stop")
///
/// Clips are matched by file name (case doesn't matter), so a clip can be replaced by dropping in a
/// new file with the same name. While app sound is off (HUD speaker icon), nothing is played,
/// except the "Sound Off" confirmation itself.
///
/// No setup needed: like the other systems it creates itself at startup if it isn't in the scene.
/// The clips come from Assets/Resources/VoiceLinesLibrary.asset, which the Editor keeps in sync
/// with Assets/Audio (Tools → Refresh Voice Lines runs it by hand).
/// </summary>
public class VoiceLines : MonoBehaviour
{
    private const string AudioFolder = "Assets/Audio";
    private const string LibraryResource = "VoiceLinesLibrary";

    [Tooltip("Optional extra clips. The clips in Assets/Audio are found automatically.")]
    [SerializeField] private AudioClip[] clips = Array.Empty<AudioClip>();

    [SerializeField, Range(0f, 1f)] private float volume = 1f;
    [SerializeField] private string startupClip = "Hello sir";
    [Tooltip("Wait a moment at startup so the glasses' display and audio are ready")]
    [SerializeField] private float startupDelay = 1.5f;

    [Tooltip("Pause speech recognition while a line plays. Restarting the microphone mid-line makes Android " +
             "switch the glasses' audio (the line glitches), and the app could hear its own \"Going Up\" as a command.")]
    [SerializeField] private bool pauseListeningWhilePlaying = true;

    [Tooltip("Seconds between stopping the microphone and starting the line, so the audio has switched back first")]
    [SerializeField, Range(0f, 0.5f)] private float micReleaseDelay = 0.1f;

    [Tooltip("Voice command → clip name")]
    [SerializeField] private Line[] commandLines =
    {
        new Line("mic on", "Mic On"),
        new Line("mic off", "Mic Off"),
        new Line("hand on", "Hands on"),
        new Line("hand off", "Hands off"),
        new Line("camera on", "Camera on"),
        new Line("camera off", "Camera Off"),
        new Line("sound on", "Sound On"),
        new Line("sound off", "Sound Off"),
        new Line("go forward", "Going Forward"),
        new Line("stop", "Stopping"),
    };

    [SerializeField] private string standClip = "Going Up";
    [SerializeField] private string sitClip = "Going Down";
    [SerializeField] private string walkClip = "Going Forward";
    [SerializeField] private string stopClip = "Stopping";

    [Serializable]
    public class Line
    {
        public string command;
        public string clip;
        public Line(string command, string clip) { this.command = command; this.clip = clip; }
    }

    private readonly Dictionary<string, AudioClip> byName = new Dictionary<string, AudioClip>(StringComparer.OrdinalIgnoreCase);
    private AudioSource source;
    private Coroutine pending; // a line waiting for micReleaseDelay
    private VoiceCommands voice;
    private HeraclesBluetooth robot;
    private XrealHud hud;

    /// <summary>App sound on/off, as shown by the HUD speaker icon.</summary>
    private static bool SoundOn => !AudioListener.pause && AudioListener.volume > 0.001f;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        if (FindAnyObjectByType<VoiceLines>() != null) return;
        new GameObject("VoiceLines").AddComponent<VoiceLines>();
    }

    private IEnumerator Start()
    {
        var library = Resources.Load<VoiceLinesLibrary>(LibraryResource);
        if (library != null)
            foreach (var c in library.clips)
                if (c != null) byName[c.name] = c;
        foreach (var c in clips)
            if (c != null) byName[c.name] = c;
        if (byName.Count == 0)
            Debug.LogWarning("[VoiceLines] No clips found. In the Editor, run Tools → Refresh Voice Lines, then build again.");

        // Load (decompress) every clip now. Otherwise each clip is loaded the first time it plays,
        // which can make that line start late or stutter.
        foreach (var c in byName.Values)
            if (c.loadState == AudioDataLoadState.Unloaded) c.LoadAudioData();

        EnsureAudioListener();

        source = gameObject.AddComponent<AudioSource>();
        source.playOnAwake = false;
        source.spatialBlend = 0f; // plain stereo "in your ear", not placed in 3D

        voice = FindAnyObjectByType<VoiceCommands>();
        robot = FindAnyObjectByType<HeraclesBluetooth>();
        hud = FindAnyObjectByType<XrealHud>();

        if (voice != null)
        {
            voice.AddCommands("sound on", "sound off");
            voice.OnCommand += OnVoiceCommand;
        }
        if (robot != null) robot.OnCommandSent += OnRobotCommand;

        Debug.Log($"[VoiceLines] Ready: {byName.Count} clips, sound {(SoundOn ? "on" : "off")}, " +
                  $"listeners {FindObjectsByType<AudioListener>(FindObjectsSortMode.None).Length}.");

        yield return new WaitForSecondsRealtime(startupDelay);
        Play(startupClip);
    }

    // Without an AudioListener in the scene, Unity plays nothing at all
    private static void EnsureAudioListener()
    {
        var listeners = FindObjectsByType<AudioListener>(FindObjectsSortMode.None);
        foreach (var l in listeners)
            if (l.isActiveAndEnabled) return;

        var cam = Camera.main;
        var host = cam != null ? cam.gameObject : new GameObject("AudioListener");
        if (host.TryGetComponent<AudioListener>(out var existing)) existing.enabled = true;
        else host.AddComponent<AudioListener>();
        Debug.LogWarning($"[VoiceLines] No active AudioListener in the scene; added one to '{host.name}'.");
    }

    private void OnDestroy()
    {
        if (voice != null) voice.OnCommand -= OnVoiceCommand;
        if (robot != null) robot.OnCommandSent -= OnRobotCommand;
    }

    private void OnRobotCommand(HeraclesBluetooth.Command command)
    {
        switch (command)
        {
            case HeraclesBluetooth.Command.Stand: Play(standClip); break;
            case HeraclesBluetooth.Command.Sit: Play(sitClip); break;
            case HeraclesBluetooth.Command.Walk: Play(walkClip); break;
            case HeraclesBluetooth.Command.Stop: Play(stopClip); break;
        }
    }

    private void OnVoiceCommand(string command)
    {
        if (command == "sound off")
        {
            Play(ClipFor(command), ignoreMute: true); // say it, then go quiet
            SetSound(false);
            return;
        }
        if (command == "sound on")
        {
            SetSound(true);
            Play(ClipFor(command));
            return;
        }
        // Robot commands get their line from OnRobotCommand (so gestures and UI buttons get one too)
        if (command == "go forward" || command == "stop") return;

        string clip = ClipFor(command);
        if (clip != null) Play(clip);
    }

    private string ClipFor(string command)
    {
        foreach (var line in commandLines)
            if (string.Equals(line.command, command, StringComparison.OrdinalIgnoreCase)) return line.clip;
        return null;
    }

    private void SetSound(bool on)
    {
        if (hud != null) hud.SetSound(on);
        else
        {
            AudioListener.pause = !on;
            if (on && AudioListener.volume <= 0.001f) AudioListener.volume = 1f;
        }
    }

    /// <summary>Plays a clip by file name (without extension). Stops the line that was playing.</summary>
    public void Play(string clipName, bool ignoreMute = false)
    {
        if (string.IsNullOrEmpty(clipName) || source == null) return;
        if (!ignoreMute && !SoundOn) return; // muted: skip instead of queuing it for later
        if (!byName.TryGetValue(clipName, out var clip))
        {
            Debug.LogWarning($"[VoiceLines] No clip named \"{clipName}\" in {AudioFolder}.");
            return;
        }
        source.Stop();
        if (pending != null) StopCoroutine(pending);

        float delay = 0f;
        if (pauseListeningWhilePlaying && voice != null)
        {
            // Microphone off for the whole line (plus a little), then it restarts by itself
            voice.PauseListening(micReleaseDelay + clip.length + 0.3f);
            delay = micReleaseDelay;
        }
        pending = StartCoroutine(PlayAfter(clip, delay, ignoreMute));
    }

    private IEnumerator PlayAfter(AudioClip clip, float delay, bool ignoreMute)
    {
        if (delay > 0f) yield return new WaitForSecondsRealtime(delay);
        pending = null;
        source.ignoreListenerPause = ignoreMute; // lets "Sound Off" finish after app sound is paused
        source.clip = clip;
        source.volume = volume;
        source.Play();
        Debug.Log($"[VoiceLines] Playing \"{clip.name}\"");
    }

}
