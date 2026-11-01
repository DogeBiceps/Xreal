using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;

/// <summary>
/// Reads an MJPEG stream (HTTP multipart/x-mixed-replace) on a background thread, e.g. from the
/// ATOM Matrix that forwards OpenMV frames ("http://192.168.4.1/"). Keeps only the newest JPEG,
/// and reconnects by itself when the stream stops.
///
/// Plain .NET (no Unity calls), so it can run on its own thread. Uses a raw socket instead of
/// UnityWebRequest, because Android and Unity block plain http:// downloads by default.
/// </summary>
public sealed class MjpegStreamClient : IDisposable
{
    /// <summary>Largest frame accepted; the ATOM sends at most 40 000 bytes.</summary>
    public const int MaxFrameBytes = 512 * 1024;

    /// <summary>Short state, e.g. "connected" or "connecting to 192.168.4.1:80…".</summary>
    public string Status => status;

    public bool IsConnected => connected;

    /// <summary>Number of JPEG frames received since start.</summary>
    public int FramesReceived => framesReceived;

    private readonly string host;
    private readonly int port;
    private readonly string path;
    private readonly Action<string> log;
    private readonly int timeoutMs;

    private volatile bool running = true;
    private volatile bool connected;
    private volatile string status = "starting…";
    private int framesReceived;

    private readonly object frameLock = new object();
    private byte[] latest;
    private volatile TcpClient tcp;

    /// <param name="url">Stream address, e.g. "http://192.168.4.1/"</param>
    /// <param name="log">Called (from the background thread) when the status changes</param>
    /// <param name="timeoutMs">Reconnect when no data arrives for this long</param>
    public MjpegStreamClient(string url, Action<string> log = null, int timeoutMs = 3000)
    {
        var uri = new Uri(url);
        host = uri.Host;
        port = uri.Port > 0 ? uri.Port : 80;
        path = string.IsNullOrEmpty(uri.PathAndQuery) ? "/" : uri.PathAndQuery;
        this.log = log;
        this.timeoutMs = timeoutMs;
        new Thread(Run) { IsBackground = true, Name = "MjpegStream" }.Start();
    }

    /// <summary>Returns the newest JPEG received since the last call, or false if there is none.</summary>
    public bool TryTakeFrame(out byte[] jpeg)
    {
        lock (frameLock)
        {
            jpeg = latest;
            latest = null;
        }
        return jpeg != null;
    }

    public void Dispose()
    {
        running = false;
        try { tcp?.Close(); } catch (Exception) { } // unblocks a pending read
    }

    // ---------------------------------------------------------------- background thread

    private void Run()
    {
        while (running)
        {
            try
            {
                ReadStream();
            }
            catch (Exception e)
            {
                if (running)
                {
                    var inner = (e as AggregateException)?.InnerException ?? e;
                    SetStatus($"no stream from {host} ({inner.Message}), retrying…");
                }
            }
            connected = false;
            try { tcp?.Close(); } catch (Exception) { }
            tcp = null;
            for (int i = 0; running && i < 20; i++) Thread.Sleep(100); // retry after 2 s
        }
    }

    private void ReadStream()
    {
        SetStatus($"connecting to {host}:{port}…");
        tcp = new TcpClient { NoDelay = true, ReceiveBufferSize = 256 * 1024 };
        if (!tcp.ConnectAsync(host, port).Wait(timeoutMs))
            throw new TimeoutException("no answer");

        var net = tcp.GetStream();
        net.ReadTimeout = timeoutMs;
        net.WriteTimeout = timeoutMs;
        var request = Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: {host}\r\n\r\n");
        net.Write(request, 0, request.Length);
        var input = new BufferedStream(net, 64 * 1024);

        string statusLine = ReadLine(input);
        if (!statusLine.StartsWith("HTTP/1.") || !statusLine.Contains(" 200"))
            throw new IOException("unexpected answer: " + statusLine);
        while (ReadLine(input).Length > 0) { } // skip the response headers

        connected = true;
        SetStatus("connected");

        // Each part: "--frame", "Content-Type: image/jpeg", "Content-Length: N", "", N bytes of JPEG
        while (running)
        {
            int length = -1;
            while (true)
            {
                string line = ReadLine(input);
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    int.TryParse(line.Substring(15).Trim(), out length);
                else if (line.Length == 0 && length >= 0)
                    break; // end of this part's headers
            }
            if (length < 4 || length > MaxFrameBytes)
                throw new IOException("bad frame length " + length);

            var jpeg = new byte[length];
            ReadExact(input, jpeg);
            if (jpeg[0] != 0xFF || jpeg[1] != 0xD8) continue; // not a JPEG; skip it

            lock (frameLock) latest = jpeg;
            Interlocked.Increment(ref framesReceived);
        }
    }

    private static string ReadLine(Stream s)
    {
        var sb = new StringBuilder();
        while (true)
        {
            int b = s.ReadByte();
            if (b < 0) throw new EndOfStreamException("stream closed");
            if (b == '\n') break;
            if (b != '\r') sb.Append((char)b);
            if (sb.Length > 1024) throw new IOException("header line too long");
        }
        return sb.ToString();
    }

    private static void ReadExact(Stream s, byte[] buffer)
    {
        int got = 0;
        while (got < buffer.Length)
        {
            int n = s.Read(buffer, got, buffer.Length - got);
            if (n <= 0) throw new EndOfStreamException("stream closed");
            got += n;
        }
    }

    private void SetStatus(string s)
    {
        if (status == s) return;
        status = s;
        log?.Invoke("[OpenMV] " + s);
    }
}
