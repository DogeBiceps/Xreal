using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using UnityEngine;
#if UNITY_ANDROID
using UnityEngine.Android;
#endif
using Debug = UnityEngine.Debug;

/// <summary>
/// Sends voice commands to Heracles (the robot dog) over Bluetooth.
///
/// Heracles has an HC-06 module (classic Bluetooth, serial port profile) and understands framed
/// one-character commands: "&lt;S&gt;" = stand up, "&lt;D&gt;" = sit / lay down,
/// "&lt;W&gt;" = walk forward, "&lt;X&gt;" = stop walking (stays standing). Which ones work depends on
/// the sketch on the Mega: the stand/sit sketch ignores W / X, the walk sketch ignores S / D.
/// The phone / Beam Pro that runs this app connects to the HC-06; the glasses only show the status.
///
/// Pair the HC-06 once in Android's Bluetooth settings (PIN is usually 1234) before starting the app.
/// The app then connects by name, reconnects by itself if the link drops, and shows the state
/// under the voice indicator ("Heracles: connected").
///
/// Created automatically if not in the scene, like VoiceCommands. In the Editor nothing is sent;
/// commands are only logged.
/// </summary>
public class HeraclesBluetooth : MonoBehaviour
{
    /// <summary>The character sent inside the frame.</summary>
    public enum Command { Stand = 'S', Sit = 'D', Walk = 'W', Stop = 'X' }

    /// <summary>What Heracles reports it is doing ("&lt;A:STANDING&gt;"). Walking is not in the firmware yet.</summary>
    public enum RobotActivity { Unknown, Sitting, StandingUp, Standing, SittingDown, Walking }

    public enum LinkState { NotConnected, Connecting, Connected }

    [Serializable]
    public class VoiceMapping
    {
        public string word;
        public Command command;

        public VoiceMapping(string word, Command command)
        {
            this.word = word;
            this.command = command;
        }
    }

    [Header("Connection")]
    [Tooltip("Bluetooth name of Heracles' module, as shown in the phone's Bluetooth settings")]
    [SerializeField] private string deviceName = "HC-06";

    [Tooltip("Optional MAC address (e.g. 98:D3:31:F5:12:34). Used instead of the name when set.")]
    [SerializeField] private string deviceAddress = "";

    [Tooltip("Seconds between connection attempts while Heracles can't be reached")]
    [SerializeField] private float retrySeconds = 3f;

    [Tooltip("Commands that couldn't be sent within this time are dropped instead of sent late")]
    [SerializeField] private float maxCommandAgeSeconds = 5f;

    [Header("Voice")]
    [Tooltip("Defaults to the VoiceCommands in the scene")]
    [SerializeField] private VoiceCommands voice;

    [Tooltip("Which spoken word triggers which trick. The words must also be in VoiceCommands' command list.")]
    [SerializeField] private VoiceMapping[] mappings =
    {
        new VoiceMapping("stand up", Command.Stand),
        new VoiceMapping("get down", Command.Sit),
        new VoiceMapping("go forward", Command.Walk),
        new VoiceMapping("stop", Command.Stop),
    };

    /// <summary>Raised on the main thread when a command is queued for Heracles (from voice, gestures or UI).</summary>
    public event Action<Command> OnCommandSent;

    /// <summary>True while a Bluetooth link to Heracles is open.</summary>
    public bool IsConnected => connected;

    public LinkState State => connected ? LinkState.Connected : connecting ? LinkState.Connecting : LinkState.NotConnected;

    /// <summary>Short connection state, e.g. "connected" or "'HC-06' not paired".</summary>
    public string Status => status;

    /// <summary>Battery percent reported by Heracles (median, every 3 s), or -1 when unknown / not connected.</summary>
    public int BatteryPercent => battery;

    /// <summary>What Heracles reports it is doing; Unknown when not connected.</summary>
    public RobotActivity Activity => robotActivity;

    private volatile bool connected;
    private volatile bool connecting;
    private volatile int battery = -1;
    private volatile RobotActivity robotActivity = RobotActivity.Unknown;
    private volatile string status = "starting…";
    private volatile bool running;

    private readonly ConcurrentQueue<(char cmd, long time)> queue = new ConcurrentQueue<(char, long)>();
    private readonly AutoResetEvent wake = new AutoResetEvent(false);
    private readonly Stopwatch clock = Stopwatch.StartNew();

    // ---------------------------------------------------------------- setup

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Bootstrap()
    {
        if (FindAnyObjectByType<HeraclesBluetooth>() != null) return;
        Debug.Log("[Heracles] No HeraclesBluetooth in the scene; creating one.");
        new GameObject("HeraclesBluetooth").AddComponent<HeraclesBluetooth>();
    }

    private IEnumerator Start()
    {
        // The scene keeps its own saved copy of the mappings: rename old words ("up" → "stand up")
        // and add new default words if missing
        MigrateMappings();
        EnsureMapping("go forward", Command.Walk);
        EnsureMapping("stop", Command.Stop);

        if (voice == null) voice = FindAnyObjectByType<VoiceCommands>();
        if (voice != null)
        {
            foreach (var m in mappings) voice.AddCommands(m.word);
            voice.OnCommand += OnVoiceCommand;
        }
        else Debug.LogWarning("[Heracles] No VoiceCommands found; only Send() / StandUp() / SitDown() will work.");

#if UNITY_ANDROID && !UNITY_EDITOR
        const string permission = "android.permission.BLUETOOTH_CONNECT";
        if (!Permission.HasUserAuthorizedPermission(permission))
        {
            // VoiceCommands asks for the microphone at the same time, and Android shows one
            // permission dialog at a time. Wait until that dialog is gone before asking.
            SetStatus("waiting for permission…");
            yield return new WaitForSecondsRealtime(1f);
            yield return new WaitUntil(() => Application.isFocused);

            bool answered = false, granted = false;
            var callbacks = new PermissionCallbacks();
            callbacks.PermissionGranted += _ => { granted = true; answered = true; };
            callbacks.PermissionDenied += _ => answered = true;
            Permission.RequestUserPermission(permission, callbacks);
            yield return new WaitUntil(() => answered);

            if (!granted)
            {
                SetStatus("Bluetooth permission denied");
                yield break;
            }
        }

        using (var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
            activity = player.GetStatic<AndroidJavaObject>("currentActivity");

        running = true;
        new Thread(Worker) { IsBackground = true, Name = "HeraclesBluetooth" }.Start();
#else
        SetStatus("editor: not connected (commands are only logged)");
        yield break;
#endif
    }

    private void Update()
    {
        if (voice != null) voice.StatusLine = "Heracles: " + status;
    }

    private void OnDestroy()
    {
        if (voice != null) voice.OnCommand -= OnVoiceCommand;
        running = false;
        wake.Set();
    }

    // ---------------------------------------------------------------- commands

    private void OnVoiceCommand(string word)
    {
        foreach (var m in mappings)
        {
            if (string.Equals(m.word, word, StringComparison.OrdinalIgnoreCase))
            {
                Send(m.command);
                return;
            }
        }
    }

    // Renames old words in the saved mappings ("up" → "stand up", see VoiceCommands.CurrentWord),
    // drops removed ones ("sit") and duplicates
    private void MigrateMappings()
    {
        if (mappings == null) return;
        var list = new System.Collections.Generic.List<VoiceMapping>();
        bool changed = false;
        foreach (var m in mappings)
        {
            if (m == null) continue;
            string w = VoiceCommands.CurrentWord(m.word);
            if (w == null) { changed = true; continue; } // removed word
            if (w != m.word) { m.word = w; changed = true; }
            if (list.Exists(x => x.word == w)) { changed = true; continue; }
            list.Add(m);
        }
        if (changed) mappings = list.ToArray();
    }

#if UNITY_EDITOR
    // Also renames them in the Inspector, so saving the scene stores the new words
    private void OnValidate() => MigrateMappings();
#endif

    private void EnsureMapping(string word, Command command)
    {
        foreach (var m in mappings)
            if (string.Equals(m.word, word, StringComparison.OrdinalIgnoreCase)) return;
        var list = new System.Collections.Generic.List<VoiceMapping>(mappings) { new VoiceMapping(word, command) };
        mappings = list.ToArray();
    }

    public void StandUp() => Send(Command.Stand);
    public void SitDown() => Send(Command.Sit);
    public void Walk() => Send(Command.Walk);
    public void Stop() => Send(Command.Stop);

    /// <summary>Queues a command for Heracles. Safe to call from UI buttons and events.</summary>
    public void Send(Command command)
    {
        char c = (char)command;
#if UNITY_ANDROID && !UNITY_EDITOR
        if (!running)
        {
            Debug.LogWarning($"[Heracles] Bluetooth isn't running ({status}); <{c}> not sent.");
            return;
        }
        Debug.Log($"[Heracles] Queued <{c}> ({command})");
        queue.Enqueue((c, clock.ElapsedMilliseconds));
        wake.Set();
#else
        Debug.Log($"[Heracles] (editor) would send <{c}> ({command})");
#endif
        OnCommandSent?.Invoke(command);
    }

    private void SetStatus(string s)
    {
        if (status == s) return;
        status = s;
        Debug.Log("[Heracles] " + s);
    }

    /// <summary>Handles one frame from Heracles (the text between &lt; and &gt;), e.g. "B:72" or "A:STANDING".</summary>
    private void HandleFrame(string frame)
    {
        if (frame.StartsWith("B:"))
        {
            if (int.TryParse(frame.Substring(2), out int pct)) battery = Math.Max(0, Math.Min(100, pct));
        }
        else if (frame.StartsWith("A:"))
        {
            switch (frame.Substring(2))
            {
                case "SITTING": robotActivity = RobotActivity.Sitting; break;
                case "STANDING_UP": robotActivity = RobotActivity.StandingUp; break;
                case "STANDING": robotActivity = RobotActivity.Standing; break;
                case "SITTING_DOWN": robotActivity = RobotActivity.SittingDown; break;
                case "WALKING": robotActivity = RobotActivity.Walking; break;
                default: Debug.LogWarning("[Heracles] Unknown activity: " + frame); break;
            }
        }
    }

    private void ClearRobotState()
    {
        battery = -1;
        robotActivity = RobotActivity.Unknown;
    }

    // ---------------------------------------------------------------- Android Bluetooth

#if UNITY_ANDROID && !UNITY_EDITOR
    // Serial Port Profile, used by HC-05 / HC-06
    private const string SppUuid = "00001101-0000-1000-8000-00805F9B34FB";

    private AndroidJavaObject activity;

    /// <summary>An open connection. Only the worker thread creates and disposes it.</summary>
    private class Link
    {
        public AndroidJavaObject socket, input, output;
        public Thread reader;
    }

    private Link link;
    private volatile bool linkLost;

    /// <summary>Background thread: connects, sends queued commands, reconnects when the link drops.</summary>
    private void Worker()
    {
        AndroidJNI.AttachCurrentThread();
        (char cmd, long time)? retry = null;
        try
        {
            while (running)
            {
                if (link == null || linkLost)
                {
                    if (link != null)
                    {
                        CloseLink();
                        SetStatus("connection lost, reconnecting…");
                    }
                    if (!OpenLink())
                    {
                        Pause(retrySeconds);
                        continue;
                    }
                }

                (char cmd, long time) item;
                if (retry.HasValue)
                {
                    item = retry.Value;
                    retry = null;
                }
                else if (!queue.TryDequeue(out item))
                {
                    wake.WaitOne(250);
                    continue;
                }

                if (clock.ElapsedMilliseconds - item.time > maxCommandAgeSeconds * 1000f)
                {
                    Debug.LogWarning($"[Heracles] <{item.cmd}> waited too long for a connection; dropped.");
                    continue;
                }

                try
                {
                    link.output.Call("write", new[] { (sbyte)'<', (sbyte)item.cmd, (sbyte)'>' });
                    link.output.Call("flush");
                    Debug.Log($"[Heracles] Sent <{item.cmd}>");
                    SetStatus($"connected, sent <{item.cmd}>");
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[Heracles] Sending <{item.cmd}> failed ({e.Message}); reconnecting.");
                    retry = item;
                    linkLost = true;
                }
            }
        }
        catch (Exception e)
        {
            Debug.LogError("[Heracles] Bluetooth thread stopped: " + e);
            SetStatus("Bluetooth error, see log");
        }
        finally
        {
            CloseLink();
            AndroidJNI.DetachCurrentThread();
        }
    }

    private bool OpenLink()
    {
        AndroidJavaObject socket = null;
        try
        {
            using (var manager = activity.Call<AndroidJavaObject>("getSystemService", "bluetooth"))
            using (var adapter = manager?.Call<AndroidJavaObject>("getAdapter"))
            {
                if (adapter == null) { SetStatus("no Bluetooth on this device"); return false; }
                if (!adapter.Call<bool>("isEnabled")) { SetStatus("Bluetooth is off"); return false; }

                using (var device = FindDevice(adapter))
                {
                    if (device == null) return false;
                    SetStatus("connecting…");
                    connecting = true;
                    try
                    {
                        using (var uuidClass = new AndroidJavaClass("java.util.UUID"))
                        using (var uuid = uuidClass.CallStatic<AndroidJavaObject>("fromString", SppUuid))
                        {
                            socket = TryConnect(device, "createRfcommSocketToServiceRecord", uuid)
                                     ?? TryConnect(device, "createInsecureRfcommSocketToServiceRecord", uuid);
                        }
                    }
                    finally
                    {
                        connecting = false;
                    }
                }
            }
            if (socket == null)
            {
                SetStatus("can't reach Heracles (is it on?)");
                return false;
            }

            link = new Link
            {
                socket = socket,
                input = socket.Call<AndroidJavaObject>("getInputStream"),
                output = socket.Call<AndroidJavaObject>("getOutputStream"),
            };
            linkLost = false;
            ClearRobotState(); // Heracles reports battery and activity within 3 s
            link.reader = new Thread(ReadUntilClosed) { IsBackground = true, Name = "HeraclesBluetoothReader" };
            link.reader.Start(link.input);
            connected = true;
            SetStatus("connected");
            return true;
        }
        catch (Exception e)
        {
            Debug.LogWarning("[Heracles] Connecting failed: " + e.Message);
            SetStatus("connection error, retrying…");
            if (link != null) CloseLink();
            else if (socket != null)
            {
                try { socket.Call("close"); } catch (Exception) { }
                socket.Dispose();
            }
            return false;
        }
    }

    private AndroidJavaObject FindDevice(AndroidJavaObject adapter)
    {
        if (!string.IsNullOrWhiteSpace(deviceAddress))
            return adapter.Call<AndroidJavaObject>("getRemoteDevice", deviceAddress.Trim().ToUpperInvariant());

        var paired = new System.Collections.Generic.List<string>();
        using (var bonded = adapter.Call<AndroidJavaObject>("getBondedDevices"))
        using (var it = bonded.Call<AndroidJavaObject>("iterator"))
        {
            while (it.Call<bool>("hasNext"))
            {
                var device = it.Call<AndroidJavaObject>("next");
                string name = device.Call<string>("getName");
                if (string.Equals(name?.Trim(), deviceName.Trim(), StringComparison.OrdinalIgnoreCase))
                    return device;
                paired.Add(name ?? device.Call<string>("getAddress"));
                device.Dispose();
            }
        }

        string notPaired = $"'{deviceName}' not paired";
        if (status != notPaired)
            Debug.LogWarning($"[Heracles] '{deviceName}' isn't paired. Paired devices: " +
                             (paired.Count == 0 ? "none" : string.Join(", ", paired)) +
                             ". Pair it in the phone's Bluetooth settings (PIN usually 1234).");
        SetStatus(notPaired);
        return null;
    }

    private static AndroidJavaObject TryConnect(AndroidJavaObject device, string factory, AndroidJavaObject uuid)
    {
        AndroidJavaObject socket = null;
        try
        {
            socket = device.Call<AndroidJavaObject>(factory, uuid);
            socket.Call("connect"); // blocks until connected or failed
            Debug.Log($"[Heracles] Connected ({factory}).");
            return socket;
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[Heracles] {factory} failed: {e.Message}");
            if (socket != null)
            {
                try { socket.Call("close"); } catch (Exception) { }
                socket.Dispose();
            }
            return null;
        }
    }

    /// <summary>
    /// Reads Heracles' status frames ("&lt;B:72&gt;", "&lt;A:STANDING&gt;"). read() blocks until a byte
    /// arrives and returns -1 (or throws) when the link drops; that's how a lost connection is noticed.
    /// </summary>
    private void ReadUntilClosed(object state)
    {
        var input = (AndroidJavaObject)state;
        AndroidJNI.AttachCurrentThread();
        var frame = new System.Text.StringBuilder();
        bool inFrame = false;
        try
        {
            int b;
            while ((b = input.Call<int>("read")) >= 0)
            {
                char c = (char)b;
                if (c == '<') { inFrame = true; frame.Clear(); }
                else if (!inFrame) { }
                else if (c == '>') { inFrame = false; HandleFrame(frame.ToString()); }
                else if (frame.Length < 32) frame.Append(c);
                else inFrame = false; // too long: not a frame
            }
        }
        catch (Exception) { }
        finally
        {
            connected = false;
            linkLost = true;
            wake.Set();
            AndroidJNI.DetachCurrentThread();
        }
    }

    private void CloseLink()
    {
        if (link == null) return;
        try { link.socket.Call("close"); } catch (Exception) { } // also ends the reader's read()
        link.reader?.Join(1000);
        link.input?.Dispose();
        link.output?.Dispose();
        link.socket.Dispose();
        link = null;
        linkLost = false;
        connected = false;
        ClearRobotState();
    }

    private void Pause(float seconds)
    {
        for (int i = 0; running && i < seconds * 10f; i++) Thread.Sleep(100);
    }
#endif
}
