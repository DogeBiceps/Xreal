using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
#if UNITY_ANDROID
using UnityEngine.Android;
#endif
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

/// <summary>
/// Listens for voice commands with Android's built-in speech recognizer (on-device when the phone
/// supports it) and flashes a head-locked indicator when one is heard.
///   "up" / "sit" / "down"  → HeraclesBluetooth makes the robot stand / sit
///   "mic off" / "mic on"   → handled here: while off, every command except "mic on" is ignored
///   "hand off" / "hand on" → EyeHandTracker stops / starts hand tracking
///   "camera glasses" / "camera heracles" / "camera off" / "camera on" / "switch camera" → EyeCameraFeed changes the camera window
///   "testing on" / "testing off" → shows / hides the testing (debug) view: this indicator (status, mic level, words heard,
///                              command flashes) and the glasses' camera image with hand landmarks. Starts off.
///                              Everything keeps running in the background either way.
///
/// "Mic off" can't switch the microphone itself off, because then "mic on" could never be heard.
/// The recognizer keeps listening, but nothing reacts until "mic on".
///
/// Nothing needs to be set up in the scene: if no VoiceCommands exists, one is created at startup,
/// and the indicator text is created in front of the Main Camera. Add the component yourself to
/// change its settings or to hook the onUp / onDown events.
///
/// In the Editor there is no Android recognizer; press U / S / D for up / sit / down,
/// M to switch the mic on / off, H to switch hand gestures on / off, C to switch camera, X for camera off / on
/// and G for testing on / off.
/// </summary>
public class VoiceCommands : MonoBehaviour
{
    [Header("Recognition")]
    [Tooltip("Words or short phrases that count as commands. The first one heard is used; a longer phrase wins over a shorter one at the same spot. " +
             "Other scripts add their own words at startup (HeraclesBluetooth, EyeHandTracker, EyeCameraFeed), so they work even if missing here.")]
    [SerializeField] private string[] commands =
    {
        "up", "sit", "down", "mic on", "mic off", "hand on", "hand off",
        "camera glasses", "camera heracles", "camera off", "camera on", "switch camera",
        "testing on", "testing off",
    };

    // Words the recognizer often hears instead of the command words
    private static readonly Dictionary<string, string> Aliases = new Dictionary<string, string>
    {
        { "mike", "mic" }, { "microphone", "mic" }, { "mics", "mic" }, { "mic's", "mic" },
        { "hands", "hand" }, { "of", "off" },
        { "cameras", "camera" }, { "glass", "glasses" }, { "test", "testing" }, { "tests", "testing" }, { "tested", "testing" },
        { "hercules", "heracles" }, { "herakles", "heracles" }, { "heracles'", "heracles" }, { "heracles's", "heracles" },
    };

    private static readonly char[] WordSeparators = { ' ', ',', '.', '!', '?', '-' };

    [Tooltip("Recognition language (BCP-47)")]
    [SerializeField] private string language = "en-US";

    [Tooltip("Use the phone's on-device recognizer when available (offline, lower latency)")]
    [SerializeField] private bool preferOnDevice = true;

    [Tooltip("React to partial results, so the command fires while you're still speaking instead of after the pause")]
    [SerializeField] private bool usePartialResults = true;

    [Header("Indicator")]
    [Tooltip("Text used as indicator. If empty, a head-locked text is created in front of the Main Camera.")]
    [SerializeField] private TMP_Text indicator;
    [SerializeField] private Vector3 indicatorOffset = new Vector3(0f, -0.35f, 2f);
    [SerializeField] private Color idleColor = new Color(1f, 1f, 1f, 0.35f);
    [SerializeField] private Color hitColor = new Color(0.2f, 1f, 0.4f, 1f);
    [SerializeField] private float holdSeconds = 0.5f;
    [SerializeField] private float fadeSeconds = 1f;

    [Tooltip("Show a debug line under the indicator: recognizer type, mic level, last words heard, errors")]
    [SerializeField] private bool showDebug = true;

    [Header("Events")]
    public UnityEvent onUp = new UnityEvent();
    public UnityEvent onDown = new UnityEvent();

    /// <summary>Raised on the main thread with the command ("up", "sit", "hand off", …). Not raised while the mic is off.</summary>
    public event Action<string> OnCommand;

    /// <summary>False after "mic off": commands are ignored until "mic on".</summary>
    public bool CommandsEnabled { get; private set; } = true;

    /// <summary>True after "testing on": the indicator and the glasses' camera image are shown. Starts off.</summary>
    public bool DebugVisible { get; private set; }

    /// <summary>Last command heard, and when (Time.time).</summary>
    public string LastCommand { get; private set; }
    public float LastCommandTime { get; private set; } = -1f;

    /// <summary>Extra line shown under the indicator, e.g. the robot connection ("Heracles: connected").</summary>
    public string StatusLine { get; set; }

    /// <summary>True while the speech recognizer is running (mic on). False in the Editor and after a fatal error.</summary>
    public bool IsListening { get; private set; }

    /// <summary>True while listening is paused by PauseListening (e.g. while a spoken confirmation plays).</summary>
    public bool IsPaused => Time.time < pausedUntil;

    private float pausedUntil = -1f; // Time.time

    private readonly ConcurrentQueue<Action> mainThread = new ConcurrentQueue<Action>();
    private string[][] commandWords; // commands split into words, built on first use
    private string idleText = "listening…";
    private float flashStart = -100f;
    private bool firedThisUtterance;
    private string flashText = "";
#if UNITY_EDITOR
    private bool editorHandOn = true;
    private bool editorCameraOn = true;
#endif

    // Debug info (written on the main thread)
    private string recognizerName = "-";
    private float micLevel;           // 0..1, from onRmsChanged
    private string lastHeard = "";
    private int noMatchCount;
    private string lastError = "";

#if UNITY_ANDROID && !UNITY_EDITOR
    private AndroidJavaObject activity;
    private AndroidJavaObject recognizer;
    private AndroidJavaObject intent;          // used for the current recognizer
    private AndroidJavaObject onDeviceIntent;  // prefers offline
    private AndroidJavaObject serviceIntent;   // allows online recognition
    private Listener listener;
    private bool onDevice;
    private float restartAt = -1f;
    private bool resumeAfterPause;        // start listening again when the pause is over
    private float fallbackAt = -1f;       // switch from on-device to a service recognizer at this time
    private float readyDeadline = -1f;    // startListening must reach onReadyForSpeech before this
    private bool modelDownloadRequested;
    private readonly List<string[]> services = new List<string[]>(); // {package, class}
    private int serviceIndex;             // index into services; == services.Count means the phone's default
    private int errorStreak;              // consecutive hard errors on the current recognizer

    private int foundServices;

    private static readonly string[][] KnownGoogleServices =
    {
        new[] { "com.google.android.tts", "com.google.android.apps.speech.tts.googletts.service.GoogleTTSRecognitionService" },
        new[] { "com.google.android.googlequicksearchbox", "com.google.android.voicesearch.serviceapi.GoogleRecognitionService" },
    };

    // Preferred recognition services, most reliable first
    private static readonly string[] PreferredPackages =
    {
        "com.google.android.tts",                  // Speech Services by Google
        "com.google.android.googlequicksearchbox", // Google app
        "com.google.android.as",                   // Android System Intelligence
    };
#endif

    // ---------------------------------------------------------------- setup

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        if (FindAnyObjectByType<VoiceCommands>() != null) return;
        Debug.Log("[VoiceCommands] No VoiceCommands in the scene; creating one.");
        new GameObject("VoiceCommands").AddComponent<VoiceCommands>();
    }

    private void Awake()
    {
        AddCommands("mic on", "mic off", "testing on", "testing off"); // handled here, so always needed
    }

    private void Start()
    {
        if (indicator == null) indicator = CreateIndicator();
        SetIdle("starting…");

        // Lists the audio inputs (shows whether the glasses' mic is seen).
        // Using the Microphone API also makes Unity add RECORD_AUDIO to the manifest.
        Debug.Log("[VoiceCommands] Microphones: " + string.Join(", ", Microphone.devices));

#if UNITY_ANDROID && !UNITY_EDITOR
        if (Permission.HasUserAuthorizedPermission(Permission.Microphone))
        {
            StartRecognizer();
        }
        else
        {
            var callbacks = new PermissionCallbacks();
            callbacks.PermissionGranted += _ => mainThread.Enqueue(StartRecognizer);
            callbacks.PermissionDenied += _ => mainThread.Enqueue(() =>
            {
                IsListening = false;
                SetIdle("mic permission denied");
            });
            Permission.RequestUserPermission(Permission.Microphone, callbacks);
        }
#else
        SetIdle("editor: U / S / D, M = mic, H = hand, C / X = camera");
#endif
    }

    private TMP_Text CreateIndicator()
    {
        var cam = Camera.main;
        var go = new GameObject("VoiceIndicator");
        if (cam != null) go.transform.SetParent(cam.transform, false);
        go.transform.localPosition = indicatorOffset;
        go.transform.localRotation = Quaternion.identity;

        var text = go.AddComponent<TextMeshPro>();
        text.fontSize = 1.2f;
        text.alignment = TextAlignmentOptions.Center;
        text.textWrappingMode = TextWrappingModes.NoWrap;
        text.rectTransform.sizeDelta = new Vector2(2f, 0.4f);
        return text;
    }

    // ---------------------------------------------------------------- update / indicator

    private void Update()
    {
        while (mainThread.TryDequeue(out var action)) action();

#if UNITY_ANDROID && !UNITY_EDITOR
        if (restartAt > 0f && Time.time >= restartAt)
        {
            restartAt = -1f;
            if (IsPaused) resumeAfterPause = true; // wait until the voice line is done
            else StartListening();
        }
        if (resumeAfterPause && !IsPaused)
        {
            resumeAfterPause = false;
            StartListening();
        }
        if (fallbackAt > 0f && Time.time >= fallbackAt)
        {
            fallbackAt = -1f;
            NextService();
        }
        if (readyDeadline > 0f && Time.time >= readyDeadline)
        {
            readyDeadline = -1f;
            lastError = "no response";
            Debug.LogWarning($"[VoiceCommands] Recognizer '{recognizerName}' never started listening; trying the next one.");
            NextService();
        }
#endif

#if ENABLE_INPUT_SYSTEM && UNITY_EDITOR
        var kb = Keyboard.current;
        if (kb != null)
        {
            if (kb.uKey.wasPressedThisFrame) Fire("up");
            if (kb.sKey.wasPressedThisFrame) Fire("sit");
            if (kb.dKey.wasPressedThisFrame) Fire("down");
            if (kb.mKey.wasPressedThisFrame) Fire(CommandsEnabled ? "mic off" : "mic on");
            if (kb.hKey.wasPressedThisFrame)
            {
                editorHandOn = !editorHandOn;
                Fire(editorHandOn ? "hand on" : "hand off");
            }
            if (kb.cKey.wasPressedThisFrame) Fire("switch camera");
            if (kb.gKey.wasPressedThisFrame) Fire(DebugVisible ? "testing off" : "testing on");
            if (kb.xKey.wasPressedThisFrame)
            {
                editorCameraOn = !editorCameraOn;
                Fire(editorCameraOn ? "camera on" : "camera off");
            }
        }
#endif

        UpdateIndicator();
    }

    private void UpdateIndicator()
    {
        if (indicator == null) return;

        // Hidden unless "testing on"; recognition keeps running either way
        if (indicator.enabled != DebugVisible) indicator.enabled = DebugVisible;
        if (!DebugVisible) return;
        float t = Time.time - flashStart;
        bool flashing = t < holdSeconds + fadeSeconds;
        if (t < holdSeconds) indicator.color = hitColor;
        else if (flashing) indicator.color = Color.Lerp(hitColor, idleColor, (t - holdSeconds) / fadeSeconds);
        else indicator.color = idleColor;

        string text = flashing ? flashText : CommandsEnabled ? idleText : "mic off – say \"mic on\"";
        if (!string.IsNullOrEmpty(StatusLine)) text += "\n<size=50%>" + StatusLine + "</size>";
        if (showDebug) text += "\n<size=40%><alpha=#FF>" + DebugLine() + "</size>";
        if (indicator.text != text) indicator.text = text;
    }

    private string DebugLine()
    {
        int bars = Mathf.Clamp(Mathf.RoundToInt(micLevel * 10f), 0, 10);
        string meter = new string('|', bars) + new string('.', 10 - bars);
        string heard = string.IsNullOrEmpty(lastHeard) ? "-" : "\"" + lastHeard + "\"";
        string err = string.IsNullOrEmpty(lastError) ? "" : "  err " + lastError;
        string found = "";
#if UNITY_ANDROID && !UNITY_EDITOR
        found = $"  ({foundServices} found)";
#endif
        return $"{recognizerName}{found}  mic [{meter}]  heard {heard}  no-match {noMatchCount}{err}";
    }

    private void SetIdle(string text)
    {
        idleText = text;
    }

    /// <summary>
    /// Adds words or phrases to listen for, if not already in the list. Scripts call this at startup
    /// with the commands they handle, so a list edited in the Inspector can't leave them out.
    /// </summary>
    public void AddCommands(params string[] words)
    {
        var list = new List<string>(commands);
        foreach (var w in words)
        {
            string word = w?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(word)) continue;
            bool found = false;
            foreach (var c in list)
                if (string.Equals(c.Trim(), word, StringComparison.OrdinalIgnoreCase)) found = true;
            if (!found) list.Add(word);
        }
        if (list.Count == commands.Length) return;
        commands = list.ToArray();
        commandWords = null; // rebuilt on next use
    }

    /// <summary>Flashes a text on the indicator without firing a command (e.g. for hand gestures).</summary>
    public void Flash(string text)
    {
        flashText = text;
        flashStart = Time.time;
    }

    private void Fire(string command)
    {
        if (command == "mic off") CommandsEnabled = false;
        else if (command == "mic on") CommandsEnabled = true;
        else if (command == "testing on" && CommandsEnabled) DebugVisible = true;
        else if (command == "testing off" && CommandsEnabled) DebugVisible = false;
        else if (!CommandsEnabled)
        {
            Debug.Log($"[VoiceCommands] Ignored \"{command}\": mic is off (say \"mic on\").");
            return;
        }

        LastCommand = command;
        LastCommandTime = Time.time;
        Debug.Log($"[VoiceCommands] Command: {command}");

        flashText = command == "up" ? "▲ UP"
            : command == "down" ? "▼ DOWN"
            : command == "sit" ? "▼ SIT"
            : command.ToUpperInvariant();
        flashStart = Time.time;

        if (command == "up") onUp.Invoke();
        else if (command == "down") onDown.Invoke();
        OnCommand?.Invoke(command);
    }

    /// <summary>
    /// Returns the first command (word or phrase) found in any of the hypotheses, or null.
    /// Common mishearings are fixed first ("mike on" → "mic on", "hands of" → "hand off").
    /// </summary>
    private string FindCommand(List<string> hypotheses)
    {
        if (commandWords == null)
        {
            commandWords = new string[commands.Length][];
            for (int c = 0; c < commands.Length; c++)
                commandWords[c] = commands[c].ToLowerInvariant().Split(WordSeparators, StringSplitOptions.RemoveEmptyEntries);
        }

        foreach (var h in hypotheses)
        {
            if (string.IsNullOrEmpty(h)) continue;
            var words = h.ToLowerInvariant().Split(WordSeparators, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < words.Length; i++)
                if (Aliases.TryGetValue(words[i], out var fixedWord)) words[i] = fixedWord;

            for (int start = 0; start < words.Length; start++)
            {
                int best = -1;
                for (int c = 0; c < commandWords.Length; c++)
                {
                    if (best >= 0 && commandWords[c].Length <= commandWords[best].Length) continue;
                    if (MatchesAt(words, start, commandWords[c])) best = c;
                }
                if (best >= 0) return commands[best].ToLowerInvariant();
            }
        }
        return null;
    }

    private static bool MatchesAt(string[] words, int start, string[] phrase)
    {
        if (phrase.Length == 0 || start + phrase.Length > words.Length) return false;
        for (int i = 0; i < phrase.Length; i++)
            if (words[start + i] != phrase[i]) return false;
        return true;
    }

    /// <summary>
    /// Stops listening for a while, e.g. while a spoken confirmation plays, then resumes by itself.
    /// Otherwise the recognizer restarts the microphone in the middle of the clip (Android then switches
    /// the glasses' audio, which makes the clip glitch), and it could hear "Going Up" / "Going Down"
    /// from the speakers as new commands.
    /// </summary>
    public void PauseListening(float seconds)
    {
        pausedUntil = Mathf.Max(pausedUntil, Time.time + seconds);
#if UNITY_ANDROID && !UNITY_EDITOR
        if (recognizer == null) return;
        restartAt = -1f;
        readyDeadline = -1f;
        resumeAfterPause = true;
        RunOnUi(() => recognizer?.Call("cancel"));
#endif
    }

    // Called on the main thread with the recognizer's hypotheses
    private void HandleHypotheses(List<string> hypotheses, bool isFinal)
    {
        if (IsPaused) return; // heard while a voice line plays: probably the app's own voice
        if (hypotheses.Count > 0 && !string.IsNullOrEmpty(hypotheses[0])) lastHeard = hypotheses[0];
        if (hypotheses.Count > 0)
            Debug.Log($"[VoiceCommands] {(isFinal ? "Final" : "Partial")}: {string.Join(" | ", hypotheses)}");

        if (!firedThisUtterance)
        {
            string command = FindCommand(hypotheses);
            if (command != null)
            {
                firedThisUtterance = true;
                Fire(command);
            }
        }
    }

    // ---------------------------------------------------------------- Android recognizer

#if UNITY_ANDROID && !UNITY_EDITOR
    private const string Speech = "android.speech.SpeechRecognizer";

    private void StartRecognizer()
    {
        using (var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
            activity = player.GetStatic<AndroidJavaObject>("currentActivity");

        onDeviceIntent = BuildIntent(true);
        serviceIntent = BuildIntent(false);
        intent = onDeviceIntent;
        listener = new Listener(this);
        FindServices();
        CreateRecognizer(preferOnDevice);
    }

    private AndroidJavaObject BuildIntent(bool preferOffline)
    {
        var i = new AndroidJavaObject("android.content.Intent", "android.speech.action.RECOGNIZE_SPEECH");
        i.Call<AndroidJavaObject>("putExtra", "android.speech.extra.LANGUAGE_MODEL", "free_form");
        i.Call<AndroidJavaObject>("putExtra", "android.speech.extra.LANGUAGE", language);
        i.Call<AndroidJavaObject>("putExtra", "android.speech.extra.PARTIAL_RESULTS", usePartialResults);
        i.Call<AndroidJavaObject>("putExtra", "android.speech.extra.MAX_RESULTS", 5);
        // Only the on-device recognizer should insist on offline: services return error 13
        // ("language unavailable") when offline is preferred and no offline model is installed.
        if (preferOffline) i.Call<AndroidJavaObject>("putExtra", "android.speech.extra.PREFER_OFFLINE", true);
        i.Call<AndroidJavaObject>("putExtra", "calling_package", Application.identifier);

        // Bias recognition toward the command words (Android 13+)
        var bias = new AndroidJavaObject("java.util.ArrayList");
        foreach (var c in commands) bias.Call<bool>("add", c);
        i.Call<AndroidJavaObject>("putStringArrayListExtra", "android.speech.extra.BIASING_STRINGS", bias);
        return i;
    }

    private void CreateRecognizer(bool tryOnDevice)
    {
        RunOnUi(() =>
        {
            using (var sr = new AndroidJavaClass(Speech))
            {
                if (recognizer != null)
                {
                    recognizer.Call("destroy");
                    recognizer.Dispose();
                    recognizer = null;
                }

                onDevice = tryOnDevice && sr.CallStatic<bool>("isOnDeviceRecognitionAvailable", activity);
                if (onDevice)
                {
                    recognizer = sr.CallStatic<AndroidJavaObject>("createOnDeviceSpeechRecognizer", activity);
                }
                else if (serviceIndex >= 0 && serviceIndex < services.Count)
                {
                    using (var component = new AndroidJavaObject("android.content.ComponentName",
                               services[serviceIndex][0], services[serviceIndex][1]))
                        recognizer = sr.CallStatic<AndroidJavaObject>("createSpeechRecognizer", activity, component);
                }
                else if (sr.CallStatic<bool>("isRecognitionAvailable", activity))
                {
                    recognizer = sr.CallStatic<AndroidJavaObject>("createSpeechRecognizer", activity);
                }

                if (recognizer == null)
                {
                    mainThread.Enqueue(() =>
                    {
                        IsListening = false;
                        SetIdle("no speech recognizer on this phone");
                    });
                    Debug.LogError("[VoiceCommands] No speech recognition service available.");
                    return;
                }

                recognizer.Call("setRecognitionListener", listener);
                intent = onDevice ? onDeviceIntent : serviceIntent;
                string service = "?";
                try
                {
                    using (var secure = new AndroidJavaClass("android.provider.Settings$Secure"))
                    using (var resolver = activity.Call<AndroidJavaObject>("getContentResolver"))
                        service = secure.CallStatic<string>("getString", resolver, "voice_recognition_service") ?? "?";
                }
                catch (Exception) { }
                string name = onDevice ? "on-device"
                    : serviceIndex >= 0 && serviceIndex < services.Count ? services[serviceIndex][0]
                    : "default service";
                mainThread.Enqueue(() =>
                {
                    recognizerName = name;
                    lastError = "";
                    noMatchCount = 0;
                });
                Debug.Log($"[VoiceCommands] Recognizer created: {name} (phone's default service: {service})");
            }
            mainThread.Enqueue(StartListening);
        });
    }

    private void StartListening()
    {
        firedThisUtterance = false;
        readyDeadline = Time.time + 5f;
        RunOnUi(() => recognizer?.Call("startListening", intent));
    }

    /// <summary>Lists the speech recognition services on the phone, preferred ones first.</summary>
    private void FindServices()
    {
        services.Clear();
        var all = new List<string[]>();
        try
        {
            using (var pm = activity.Call<AndroidJavaObject>("getPackageManager"))
            using (var query = new AndroidJavaObject("android.content.Intent", "android.speech.RecognitionService"))
            using (var list = pm.Call<AndroidJavaObject>("queryIntentServices", query, 0))
            {
                int n = list.Call<int>("size");
                for (int i = 0; i < n; i++)
                {
                    using (var info = list.Call<AndroidJavaObject>("get", i))
                    using (var si = info.Get<AndroidJavaObject>("serviceInfo"))
                        all.Add(new[] { si.Get<string>("packageName"), si.Get<string>("name") });
                }
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning("[VoiceCommands] Could not list recognition services: " + e.Message);
        }

        foreach (var pkg in PreferredPackages)
            foreach (var svc in all)
                if (svc[0] == pkg) services.Add(svc);

        // If the list came back without Google (e.g. the app isn't allowed to see it), try the known ones by name
        foreach (var known in KnownGoogleServices)
        {
            bool listed = false;
            foreach (var svc in all) if (svc[0] == known[0]) listed = true;
            if (!listed) services.Add(known);
        }
        foundServices = all.Count;
        foreach (var svc in all)
            if (!services.Contains(svc)) services.Add(svc);

        Debug.Log("[VoiceCommands] Recognition services: " +
                  (services.Count == 0 ? "none" : string.Join(", ", services.ConvertAll(x => x[0] + "/" + x[1]))));
    }

    /// <summary>Switch to the next service recognizer (preferred first, then the phone's default).</summary>
    private void NextService()
    {
        restartAt = -1f;
        if (onDevice) { onDevice = false; serviceIndex = 0; }
        else serviceIndex++;

        errorStreak = 0;
        if (serviceIndex > services.Count)
        {
            IsListening = false;
            SetIdle("no working speech recognizer");
            Debug.LogError("[VoiceCommands] Tried every recognizer; none worked. See the errors above.");
            return;
        }
        CreateRecognizer(false);
    }

    private void ScheduleRestart(float delay)
    {
        restartAt = Time.time + delay;
    }

    private void RunOnUi(Action action)
    {
        activity.Call("runOnUiThread", new AndroidJavaRunnable(() =>
        {
            try { action(); }
            catch (Exception e) { Debug.LogError("[VoiceCommands] " + e); }
        }));
    }

    // Called on the main thread
    private void HandleError(int code)
    {
        // Errors right after PauseListening's cancel() aren't real problems; just resume after the pause
        if (IsPaused)
        {
            readyDeadline = -1f;
            resumeAfterPause = true;
            return;
        }

        if (code == 7) noMatchCount++;
        else if (code != 6) lastError = code.ToString();
        if (code != 7 && code != 6) Debug.LogWarning($"[VoiceCommands] Recognizer error {code}");
        switch (code)
        {
            case 6: // ERROR_SPEECH_TIMEOUT
            case 7: // ERROR_NO_MATCH
                errorStreak = 0;
                SetIdle("listening…");
                ScheduleRestart(0.1f);
                break;
            case 9: // ERROR_INSUFFICIENT_PERMISSIONS
                IsListening = false;
                SetIdle("mic permission missing");
                Debug.LogError("[VoiceCommands] Missing RECORD_AUDIO permission.");
                break;
            case 12: // ERROR_LANGUAGE_NOT_SUPPORTED
            case 13: // ERROR_LANGUAGE_UNAVAILABLE
                readyDeadline = -1f;
                if (onDevice)
                {
                    Debug.LogWarning($"[VoiceCommands] On-device model for {language} isn't installed (error {code}); " +
                                     "requesting download and using a service recognizer meanwhile.");
                    if (!modelDownloadRequested)
                    {
                        modelDownloadRequested = true;
                        RunOnUi(() => recognizer?.Call("triggerModelDownload", onDeviceIntent));
                    }
                    fallbackAt = Time.time + 1.5f; // give the download request time to go out
                }
                else
                {
                    Debug.LogWarning($"[VoiceCommands] '{recognizerName}' can't do {language} (error {code}); trying the next one.");
                    NextService();
                }
                break;
            case 8: // ERROR_RECOGNIZER_BUSY
                RunOnUi(() => recognizer?.Call("cancel"));
                ScheduleRestart(0.5f);
                break;
            default:
                if (++errorStreak >= 3)
                {
                    Debug.LogWarning($"[VoiceCommands] '{recognizerName}' keeps failing (error {code}); trying the next one.");
                    NextService();
                }
                else
                {
                    Debug.LogWarning($"[VoiceCommands] Recognizer error {code}; restarting.");
                    ScheduleRestart(1f);
                }
                break;
        }
    }

    private void OnApplicationPause(bool paused)
    {
        if (recognizer == null) return;
        if (paused)
        {
            restartAt = -1f;
            IsListening = false; // set again by onReadyForSpeech after the restart
            RunOnUi(() => recognizer?.Call("cancel"));
        }
        else
        {
            ScheduleRestart(0.3f);
        }
    }

    private void OnDestroy()
    {
        if (recognizer == null || activity == null) return;
        var r = recognizer;
        recognizer = null;
        activity.Call("runOnUiThread", new AndroidJavaRunnable(() =>
        {
            r.Call("destroy");
            r.Dispose();
        }));
    }

    private static List<string> ReadResults(AndroidJavaObject bundle)
    {
        var list = new List<string>();
        if (bundle == null) return list;
        using (var arr = bundle.Call<AndroidJavaObject>("getStringArrayList", "results_recognition"))
        {
            if (arr == null) return list;
            int n = arr.Call<int>("size");
            for (int i = 0; i < n; i++) list.Add(arr.Call<string>("get", i));
        }
        return list;
    }

    /// <summary>android.speech.RecognitionListener. Callbacks arrive on the Android UI thread.</summary>
    private class Listener : AndroidJavaProxy
    {
        private readonly VoiceCommands owner;

        public Listener(VoiceCommands owner) : base("android.speech.RecognitionListener")
        {
            this.owner = owner;
        }

        // Dispatch by name so newer interface methods (onSegmentResults, onLanguageDetection, …)
        // never cause a "no such method" error.
        public override AndroidJavaObject Invoke(string methodName, object[] args)
        {
            switch (methodName)
            {
                case "onReadyForSpeech":
                    owner.mainThread.Enqueue(() =>
                    {
                        owner.readyDeadline = -1f;
                        owner.IsListening = true;
                        owner.SetIdle("listening…");
                    });
                    return null;
                case "onBeginningOfSpeech":
                    owner.mainThread.Enqueue(() => owner.SetIdle("hearing…"));
                    return null;
                case "onPartialResults":
                {
                    var hyps = ReadResults(args[0] as AndroidJavaObject);
                    owner.mainThread.Enqueue(() => owner.HandleHypotheses(hyps, false));
                    return null;
                }
                case "onResults":
                {
                    var hyps = ReadResults(args[0] as AndroidJavaObject);
                    owner.mainThread.Enqueue(() =>
                    {
                        owner.errorStreak = 0;
                        owner.HandleHypotheses(hyps, true);
                        owner.SetIdle("listening…");
                        owner.ScheduleRestart(0.05f);
                    });
                    return null;
                }
                case "onError":
                {
                    int code = args[0] is int i ? i : ((AndroidJavaObject)args[0]).Call<int>("intValue");
                    owner.mainThread.Enqueue(() =>
                    {
                        owner.readyDeadline = -1f;
                        owner.HandleError(code);
                    });
                    return null;
                }
                case "onRmsChanged":
                {
                    // Roughly -2..10 dB
                    float db = args[0] is float f ? f : Convert.ToSingle(args[0]);
                    owner.mainThread.Enqueue(() => owner.micLevel = Mathf.InverseLerp(-2f, 10f, db));
                    return null;
                }
                case "onBufferReceived":
                case "onEndOfSpeech":
                case "onEvent":
                case "onSegmentResults":
                case "onEndOfSegmentedSession":
                case "onLanguageDetection":
                    return null;
                default:
                    return base.Invoke(methodName, args); // equals / hashCode / toString
            }
        }
    }
#endif
}
