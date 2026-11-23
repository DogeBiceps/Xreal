using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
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
/// Listens for voice commands with Vosk, an offline speech recognizer, and flashes a head-locked
/// indicator when one is heard.
///   "stand up" / "get down" → HeraclesBluetooth makes the robot stand / sit
///   "go forward" / "stop"  → HeraclesBluetooth makes the robot walk / stop
///   (Two-word commands are much harder to mishear than "up" / "down" / "forward" / "sit". Old words
///    saved in the scene are renamed or removed automatically, see RenamedCommands / RemovedCommands.)
///   "mic off" / "mic on"   → handled here: while off, every command except "mic on" is ignored
///   "hand off" / "hand on" → EyeHandTracker stops / starts hand tracking
///   "camera glasses" / "camera heracles" / "camera off" / "camera on" / "switch camera" → EyeCameraFeed changes the camera window
///   "testing on" / "testing off" → shows / hides the testing (debug) view: this indicator (status, words heard,
///                              command flashes) and the glasses' camera image with hand landmarks. Starts off.
///                              Everything keeps running in the background either way.
///
/// How recognition works: Vosk only chooses between the command phrases (a "grammar"), instead of
/// trying to understand any English sentence. That makes it much less sensitive to accents: a Danish
/// "op" only has to sound more like "up" than like the other commands. It listens continuously
/// (no stop / restart between commands) and a command fires on the partial result, while you're
/// still speaking.
///
/// Needs (set up automatically by Editor/VoskSetup.cs): the Vosk Android library, added to the
/// Gradle build, and the English model in Assets/StreamingAssets/vosk-model-en (Tools → Voice →
/// Download Vosk Model). On first start the model is copied out of the app (a few seconds).
///
/// "Mic off" can't switch the microphone itself off, because then "mic on" could never be heard.
/// The recognizer keeps listening, but nothing reacts until "mic on".
///
/// Nothing needs to be set up in the scene: if no VoiceCommands exists, one is created at startup,
/// and the indicator text is created in front of the Main Camera. Add the component yourself to
/// change its settings or to hook the onUp / onDown events.
///
/// In the Editor there is no recognizer; press U / D for stand up / get down,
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
        "stand up", "get down", "mic on", "mic off", "hand on", "hand off",
        "camera glasses", "camera heracles", "camera off", "camera on", "switch camera",
        "testing on", "testing off",
    };

    // Words the recognizer may return instead of the command words (also the spellings used in the grammar below)
    private static readonly Dictionary<string, string> Aliases = new Dictionary<string, string>
    {
        { "mike", "mic" }, { "microphone", "mic" }, { "mics", "mic" }, { "mic's", "mic" },
        { "hands", "hand" }, { "of", "off" },
        { "cameras", "camera" }, { "glass", "glasses" }, { "test", "testing" }, { "tests", "testing" }, { "tested", "testing" },
        { "hercules", "heracles" }, { "herakles", "heracles" }, { "heracles'", "heracles" }, { "heracles's", "heracles" },
    };

    // Command words that the English model's vocabulary probably lacks, and the word it knows instead.
    // The grammar uses the known word; Aliases maps it back ("hercules" → "heracles").
    private static readonly Dictionary<string, string> GrammarSpelling = new Dictionary<string, string>
    {
        { "mic", "mike" }, { "heracles", "hercules" },
    };

    private static readonly char[] WordSeparators = { ' ', ',', '.', '!', '?', '-' };

    // Old command words → their replacements. Lists saved in the scene (here and in HeraclesBluetooth)
    // still hold the old words, so they're renamed when loaded.
    private static readonly Dictionary<string, string> RenamedCommands = new Dictionary<string, string>
    {
        { "up", "stand up" }, { "down", "get down" }, { "forward", "go forward" },
    };

    // Old command words that are no longer used at all (too easy to mishear)
    private static readonly HashSet<string> RemovedCommands = new HashSet<string> { "sit" };

    /// <summary>
    /// The current name of a command word ("up" → "stand up"), or null if the word was removed ("sit").
    /// Other words are returned as they are.
    /// </summary>
    public static string CurrentWord(string word)
    {
        string w = word?.Trim().ToLowerInvariant();
        if (w == null || RemovedCommands.Contains(w)) return null;
        return RenamedCommands.TryGetValue(w, out var renamed) ? renamed : w;
    }

    // Renames old words in the saved list and drops duplicates
    private void MigrateCommands()
    {
        var list = new List<string>();
        foreach (var c in commands)
        {
            string w = CurrentWord(c);
            if (!string.IsNullOrEmpty(w) && !list.Contains(w)) list.Add(w);
        }
        if (list.Count == commands.Length && list.TrueForAll(w => Array.IndexOf(commands, w) >= 0)) return;
        commands = list.ToArray();
        commandWords = null;
    }

#if UNITY_EDITOR
    // Also renames them in the Inspector, so saving the scene stores the new words
    private void OnValidate() => MigrateCommands();
#endif

    [Tooltip("Folder in Assets/StreamingAssets that holds the Vosk model (with a 'uuid' file)")]
    [SerializeField] private string modelFolder = "vosk-model-en";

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

    [Tooltip("Show a debug line under the indicator: recognizer, last words heard, latency, errors")]
    [SerializeField] private bool showDebug = true;

    [Header("Events")]
    public UnityEvent onUp = new UnityEvent();
    public UnityEvent onDown = new UnityEvent();

    /// <summary>Raised on the main thread with the command ("stand up", "get down", "hand off", …). Not raised while the mic is off.</summary>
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
    private int consumedWords; // words of the current sentence already used for a command (each fires once)
    private string flashText = "";
#if UNITY_EDITOR
    private bool editorHandOn = true;
    private bool editorCameraOn = true;
#endif

    // Debug info (written on the main thread)
    private string recognizerName = "-";
    private string lastHeard = "";
    private int noMatchCount;
    private string lastError = "";
    private float utteranceStart = -1f; // first partial result of the current utterance (Time.realtimeSinceStartup)
    private int lastLatencyMs = -1;     // from the first partial result to the command firing

#if UNITY_ANDROID && !UNITY_EDITOR
    private const float SampleRate = 16000f;
    private AndroidJavaObject activity;
    private AndroidJavaObject model;          // org.vosk.Model
    private AndroidJavaObject recognizer;     // org.vosk.Recognizer
    private AndroidJavaObject speechService;  // org.vosk.android.SpeechService
    private VoskListener listener;
    private bool nativePaused;                // SpeechService.setPause(true) is in effect
    private float rebuildAt = -1f;            // commands changed: rebuild the grammar at this time
    private float restartAt = -1f;            // restart after an error / timeout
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
        MigrateCommands();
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
        SetIdle("editor: U / D, M = mic, H = hand, C / X = camera");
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
        if (nativePaused && !IsPaused) SetNativePause(false); // voice line finished: listen again
        if (rebuildAt > 0f && Time.time >= rebuildAt)
        {
            rebuildAt = -1f;
            Debug.Log("[VoiceCommands] Command list changed; rebuilding the grammar.");
            StartSpeechService();
        }
        if (restartAt > 0f && Time.time >= restartAt)
        {
            restartAt = -1f;
            StartSpeechService();
        }
#endif

#if ENABLE_INPUT_SYSTEM && UNITY_EDITOR
        var kb = Keyboard.current;
        if (kb != null)
        {
            if (kb.uKey.wasPressedThisFrame) Fire("stand up");
            if (kb.dKey.wasPressedThisFrame) Fire("get down");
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
        string heard = string.IsNullOrEmpty(lastHeard) ? "-" : "\"" + lastHeard + "\"";
        string latency = lastLatencyMs >= 0 ? $"  {lastLatencyMs} ms" : "";
        string paused = IsPaused ? "  (paused)" : "";
        string err = string.IsNullOrEmpty(lastError) ? "" : "  err " + lastError;
        return $"{recognizerName}{paused}  heard {heard}{latency}  no-match {noMatchCount}{err}";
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
            string word = CurrentWord(w);
            if (string.IsNullOrEmpty(word)) continue;
            bool found = false;
            foreach (var c in list)
                if (string.Equals(c.Trim(), word, StringComparison.OrdinalIgnoreCase)) found = true;
            if (!found) list.Add(word);
        }
        if (list.Count == commands.Length) return;
        commands = list.ToArray();
        commandWords = null; // rebuilt on next use

#if UNITY_ANDROID && !UNITY_EDITOR
        // Already listening with the old grammar: rebuild once the other scripts are done adding
        if (speechService != null) rebuildAt = Time.time + 0.5f;
#endif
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

        flashText = command == "stand up" ? "▲ STAND UP"
            : command == "get down" ? "▼ GET DOWN"
            : command == "go forward" ? "► GO FORWARD"
            : command == "stop" ? "■ STOP"
            : command.ToUpperInvariant();
        flashStart = Time.time;

        if (command == "stand up") onUp.Invoke();
        else if (command == "get down") onDown.Invoke();
        OnCommand?.Invoke(command);
    }

    private void BuildCommandWords()
    {
        if (commandWords != null) return;
        commandWords = new string[commands.Length][];
        for (int c = 0; c < commands.Length; c++)
            commandWords[c] = commands[c].ToLowerInvariant().Split(WordSeparators, StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>
    /// Returns the first command (word or phrase) found in the hypothesis at or after word fromWord,
    /// or null. endWord is the index just after the command. Common mishearings are fixed first
    /// ("mike on" → "mic on", "hands of" → "hand off").
    /// </summary>
    private string FindCommand(string hypothesis, int fromWord, out int endWord, out bool atEnd)
    {
        BuildCommandWords();
        endWord = fromWord;
        atEnd = false;
        if (string.IsNullOrEmpty(hypothesis)) return null;

        var words = hypothesis.ToLowerInvariant().Split(WordSeparators, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < words.Length; i++)
            if (Aliases.TryGetValue(words[i], out var fixedWord)) words[i] = fixedWord;

        for (int start = Mathf.Max(0, fromWord); start < words.Length; start++)
        {
            int best = -1;
            for (int c = 0; c < commandWords.Length; c++)
            {
                if (best >= 0 && commandWords[c].Length <= commandWords[best].Length) continue;
                if (MatchesAt(words, start, commandWords[c])) best = c;
            }
            if (best >= 0)
            {
                endWord = start + commandWords[best].Length;
                atEnd = endWord == words.Length;
                return commands[best].ToLowerInvariant();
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

    /// <summary>True if a longer command starts with this one ("camera" vs "camera on"): then a partial result must wait.</summary>
    private bool IsPrefixOfLongerCommand(string command)
    {
        BuildCommandWords();
        var words = command.Split(WordSeparators, StringSplitOptions.RemoveEmptyEntries);
        foreach (var other in commandWords)
            if (other.Length > words.Length && MatchesAt(other, 0, words)) return true;
        return false;
    }

    /// <summary>
    /// Stops listening for a while, e.g. while a spoken confirmation plays, then resumes by itself.
    /// The microphone stays open (no audio glitch on the glasses), but nothing it hears is used,
    /// so "Going Up" / "Going Down" from the speakers can't be taken as new commands.
    /// </summary>
    public void PauseListening(float seconds)
    {
        pausedUntil = Mathf.Max(pausedUntil, Time.time + seconds);
#if UNITY_ANDROID && !UNITY_EDITOR
        SetNativePause(true);
#endif
    }

    // Called on the main thread with the recognizer's text for the current sentence.
    // The recognizer sends the whole sentence so far each time ("mic", "mic on", "mic on", …), and
    // after a pause it carries on with the same sentence, so each command in it fires only once:
    // consumedWords marks how far the sentence has been used.
    private void HandleHypotheses(string text, bool isFinal)
    {
        if (IsPaused)
        {
            // Heard while a voice line plays (probably the app's own voice): ignore, but a finished
            // sentence still starts a new one
            if (isFinal) ResetSentence();
            return;
        }

        bool hasText = !string.IsNullOrEmpty(text);
        if (hasText)
        {
            lastHeard = text;
            if (utteranceStart < 0f) utteranceStart = Time.realtimeSinceStartup;
            Debug.Log($"[VoiceCommands] {(isFinal ? "Final" : "Partial")}: {text}");

            // Every command after the used part fires, in order ("mic on testing on" → both)
            while (true)
            {
                string command = FindCommand(text, consumedWords, out int end, out bool atEnd);
                if (command == null) break;
                // A partial "camera" at the very end could still become "camera on": wait for more
                if (!isFinal && atEnd && IsPrefixOfLongerCommand(command)) break;

                consumedWords = end;
                if (utteranceStart >= 0f) lastLatencyMs = Mathf.RoundToInt((Time.realtimeSinceStartup - utteranceStart) * 1000f);
                Fire(command);
            }

            if (isFinal && consumedWords == 0) noMatchCount++; // said something, but not a command ("[unk]")
        }

        if (isFinal) ResetSentence();
    }

    private void ResetSentence()
    {
        consumedWords = 0;
        utteranceStart = -1f;
    }

    // ---------------------------------------------------------------- Vosk (Android)

#if UNITY_ANDROID && !UNITY_EDITOR
    private void StartRecognizer()
    {
        using (var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
            activity = player.GetStatic<AndroidJavaObject>("currentActivity");

        recognizerName = "vosk";
        SetIdle("loading voice model…");
        Debug.Log($"[VoiceCommands] Loading Vosk model '{modelFolder}' from StreamingAssets…");
        try
        {
            // Copies the model out of the app's StreamingAssets to storage (only when it changed,
            // checked with the model's 'uuid' file), then loads it. Calls back on the UI thread.
            using (var storage = new AndroidJavaClass("org.vosk.android.StorageService"))
                storage.CallStatic("unpack", activity, modelFolder, "model",
                    new StorageCallback(this, isError: false), new StorageCallback(this, isError: true));
        }
        catch (Exception e)
        {
            Fail("Vosk library missing", "The Vosk Android library isn't in the build (see Editor/VoskSetup.cs): " + e.Message);
        }
    }

    private void OnModelLoaded(AndroidJavaObject loadedModel)
    {
        model = loadedModel;
        Debug.Log("[VoiceCommands] Vosk model loaded.");
        StartSpeechService();
    }

    private void OnModelFailed(string message)
    {
        Fail("voice model missing",
             $"Could not load the Vosk model from StreamingAssets/{modelFolder}: {message}. " +
             "In the Unity Editor run Tools → Voice → Download Vosk Model, then build again.");
    }

    private void Fail(string idle, string log)
    {
        IsListening = false;
        lastError = idle;
        SetIdle(idle);
        Debug.LogError("[VoiceCommands] " + log);
    }

    /// <summary>(Re)creates the recognizer with the current command grammar and starts listening.</summary>
    private void StartSpeechService()
    {
        if (model == null) return;
        StopSpeechService();

        string grammar = BuildGrammar();
        Debug.Log("[VoiceCommands] Grammar: " + grammar);
        try
        {
            recognizer = new AndroidJavaObject("org.vosk.Recognizer", model, SampleRate, grammar);
            speechService = new AndroidJavaObject("org.vosk.android.SpeechService", recognizer, SampleRate);
            if (listener == null) listener = new VoskListener(this);
            bool started = speechService.Call<bool>("startListening", listener);
            IsListening = started;
            ResetSentence();
            lastError = started ? "" : "mic busy";
            SetIdle(started ? "listening…" : "mic busy");
            if (!started)
            {
                Debug.LogWarning("[VoiceCommands] Vosk couldn't start the microphone; retrying.");
                restartAt = Time.time + 1f;
            }
            else if (IsPaused)
            {
                SetNativePause(true);
            }
        }
        catch (Exception e)
        {
            Fail("voice recognizer failed", "Could not start Vosk: " + e);
            restartAt = Time.time + 2f;
        }
    }

    private void StopSpeechService()
    {
        nativePaused = false;
        if (speechService != null)
        {
            try { speechService.Call<bool>("stop"); } catch (Exception) { }
            try { speechService.Call("shutdown"); } catch (Exception) { }
            speechService.Dispose();
            speechService = null;
        }
        if (recognizer != null)
        {
            try { recognizer.Call("close"); } catch (Exception) { }
            recognizer.Dispose();
            recognizer = null;
        }
        IsListening = false;
    }

    private void SetNativePause(bool paused)
    {
        if (speechService == null) { nativePaused = false; return; }
        if (nativePaused == paused) return;
        nativePaused = paused;
        try { speechService.Call("setPause", paused); }
        catch (Exception e) { Debug.LogWarning("[VoiceCommands] setPause failed: " + e.Message); }
        // Note: resuming does NOT start a new sentence. The recognizer carries on with the sentence it
        // was in before the pause, and its commands have already fired (that was the "mic on, mic on,
        // mic on" bug).
    }

    /// <summary>
    /// JSON list of the phrases Vosk may return: every command (spelled with words the model knows)
    /// plus "[unk]" for anything else.
    /// </summary>
    private string BuildGrammar()
    {
        var phrases = new List<string>();
        foreach (var c in commands)
        {
            var words = c.ToLowerInvariant().Split(WordSeparators, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < words.Length; i++)
                if (GrammarSpelling.TryGetValue(words[i], out var known)) words[i] = known;
            string phrase = string.Join(" ", words);
            if (phrase.Length > 0 && !phrases.Contains(phrase)) phrases.Add(phrase);
        }
        var sb = new StringBuilder("[");
        foreach (var p in phrases) sb.Append('"').Append(p.Replace("\"", "")).Append("\", ");
        sb.Append("\"[unk]\"]");
        return sb.ToString();
    }

    private static readonly Regex JsonText = new Regex("\"(?:partial|text)\"\\s*:\\s*\"(.*?)\"");

    // Called on the main thread with Vosk's JSON ({"partial" : "..."} or {"text" : "..."})
    private void HandleVoskJson(string json, bool isFinal)
    {
        var m = JsonText.Match(json ?? "");
        string text = m.Success ? m.Groups[1].Value.Replace("[unk]", "").Trim() : "";
        HandleHypotheses(text, isFinal);
    }

    private void OnApplicationPause(bool paused)
    {
        if (model == null) return;
        if (paused) StopSpeechService();        // releases the microphone
        else restartAt = Time.time + 0.3f;
    }

    private void OnDestroy()
    {
        StopSpeechService();
        if (model != null)
        {
            try { model.Call("close"); } catch (Exception) { }
            model.Dispose();
            model = null;
        }
    }

    private static string ArgToString(object arg)
    {
        if (arg is string s) return s;
        if (arg is AndroidJavaObject o) return o.Call<string>("toString");
        return arg?.ToString();
    }

    /// <summary>org.vosk.android.RecognitionListener. Callbacks arrive on the Android UI thread.</summary>
    private class VoskListener : AndroidJavaProxy
    {
        private readonly VoiceCommands owner;

        public VoskListener(VoiceCommands owner) : base("org.vosk.android.RecognitionListener")
        {
            this.owner = owner;
        }

        public override AndroidJavaObject Invoke(string methodName, object[] args)
        {
            switch (methodName)
            {
                case "onPartialResult":
                {
                    if (!owner.usePartialResults) return null;
                    string json = ArgToString(args[0]);
                    owner.mainThread.Enqueue(() => owner.HandleVoskJson(json, false));
                    return null;
                }
                case "onResult":
                case "onFinalResult":
                {
                    string json = ArgToString(args[0]);
                    owner.mainThread.Enqueue(() => owner.HandleVoskJson(json, true));
                    return null;
                }
                case "onError":
                {
                    string message = ArgToString(args[0]);
                    owner.mainThread.Enqueue(() =>
                    {
                        owner.lastError = "error";
                        Debug.LogWarning("[VoiceCommands] Vosk error: " + message + " – restarting.");
                        owner.restartAt = Time.time + 1f;
                    });
                    return null;
                }
                case "onTimeout":
                    owner.mainThread.Enqueue(() => owner.restartAt = Time.time + 0.1f);
                    return null;
                default:
                    return base.Invoke(methodName, args); // equals / hashCode / toString
            }
        }
    }

    /// <summary>org.vosk.android.StorageService.Callback, for the model's complete and error callbacks.</summary>
    private class StorageCallback : AndroidJavaProxy
    {
        private readonly VoiceCommands owner;
        private readonly bool isError;

        public StorageCallback(VoiceCommands owner, bool isError) : base("org.vosk.android.StorageService$Callback")
        {
            this.owner = owner;
            this.isError = isError;
        }

        public override AndroidJavaObject Invoke(string methodName, object[] args)
        {
            if (methodName != "onComplete") return base.Invoke(methodName, args);
            if (isError)
            {
                string message = ArgToString(args[0]);
                owner.mainThread.Enqueue(() => owner.OnModelFailed(message));
            }
            else
            {
                var loaded = args[0] as AndroidJavaObject;
                owner.mainThread.Enqueue(() => owner.OnModelLoaded(loaded));
            }
            return null;
        }
    }
#endif
}
