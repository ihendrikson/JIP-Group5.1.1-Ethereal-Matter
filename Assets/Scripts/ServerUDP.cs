using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Collections.Concurrent;
using System.Net;

/// <summary>
/// Basic UDP server that listens for text datagrams and enqueues messages.
/// Supports newline ('\n') or "<EOM>" framing.
/// Thread-safe inbox with bounded size (drops oldest when full).
/// </summary>
public class ServerUDP : IDisposable
{
    private readonly UdpClient server;
    private readonly IPEndPoint bindEndPoint;
    private readonly Thread listenerThread;
    private volatile bool open;

    private readonly ConcurrentQueue<string> inbox = new ConcurrentQueue<string>();
    // All known client endpoints (keyed by "ip:port")
    private readonly ConcurrentDictionary<string, IPEndPoint> _clients =
        new ConcurrentDictionary<string, IPEndPoint>();
    private static long NowTicks() => DateTime.UtcNow.Ticks;
    private readonly int maxMessageBufferSize;
    private readonly bool suppressWarnings;

    // Framing options
    private readonly bool splitOnNewline;
    private readonly string eomToken;

    // Logging
    private readonly Action<string> log;

    /// <param name="ip">IP to bind (e.g. "127.0.0.1" or "0.0.0.0")</param>
    /// <param name="port">Port to listen on</param>
    /// <param name="suppressWarnings">Drop warnings when buffer overflows</param>
    /// <param name="maximumMessageBufferSize">Max queued messages</param>
    /// <param name="useNewlineFraming">If true, split incoming text on '\n'; else use eomToken</param>
    /// <param name="eomToken">End-of-message token when not using newline framing (default: "&lt;EOM&gt;")</param>
    /// <param name="logger">Optional logger; default writes to Console</param>
    public ServerUDP(
        string ip,
        int port,
        bool suppressWarnings = true,
        int maximumMessageBufferSize = 100,
        bool useNewlineFraming = true,
        string eomToken = "<EOM>",
        Action<string> logger = null)
    {
        if (string.IsNullOrWhiteSpace(ip)) ip = "0.0.0.0";
        bindEndPoint = new IPEndPoint(IPAddress.Parse(ip), port);

        server = new UdpClient(bindEndPoint);
        server.Client.ReceiveBufferSize = 1 << 20; // 1MB receive buffer
        server.Client.SendBufferSize = 1 << 20;
        server.Client.ReceiveTimeout = 0;       // blocking receive

        maxMessageBufferSize = Math.Max(1, maximumMessageBufferSize);
        suppressWarnings = suppressWarnings;

        splitOnNewline = useNewlineFraming;
        this.eomToken = eomToken ?? "<EOM>";

        log = logger ?? (s => Console.WriteLine(s));

        listenerThread = new Thread(ListenLoop)
        {
            IsBackground = true,
            Name = $"ServerUDP:{bindEndPoint}"
        };
    }

    public void Connect() => StartListeningAsync();

    public void StartListeningAsync()
    {
        if (open) return;
        open = true;
        log($"[UDP] Listening @{bindEndPoint.Address}:{bindEndPoint.Port}");
        listenerThread.Start();
    }

    public void Disconnect()
    {
        open = false;
        try { server.Close(); } catch { /* ignore */ }
    }

    public bool HasMessage() => !inbox.IsEmpty;

    public string GetMessage()
    {
        return inbox.TryDequeue(out var s) ? s : string.Empty;
    }

    private void ListenLoop()
    {
        var enc = new UTF8Encoding(false);
        var remote = new IPEndPoint(IPAddress.Any, 0);

        try
        {
            while (open)
            {
                byte[] datagram;
                try
                {
                    datagram = server.Receive(ref remote); // blocking
                    var key = $"{remote.Address}:{remote.Port}";
                    _clients[key] = new IPEndPoint(remote.Address, remote.Port);

                }
                catch (ObjectDisposedException) { break; }   // socket closed during shutdown
                catch (SocketException se)
                {
                    // 10004/10054 etc.: benign during shutdown or transient; keep trying unless closed
                    if (!open) break;
                    log($"[UDP] SocketException: {se.Message}");
                    continue;
                }
                catch (Exception ex)
                {
                    if (!open) break;
                    log($"[UDP] Receive error: {ex.Message}");
                    continue;
                }

                if (datagram == null || datagram.Length == 0) continue;

                string text;
                try { text = enc.GetString(datagram, 0, datagram.Length); }
                catch (Exception ex)
                {
                    if (!suppressWarnings) log($"[UDP] UTF8 decode error: {ex.Message}");
                    continue;
                }

                if (splitOnNewline)
                {
                    // Split on '\n', ignore empty fragments
                    var parts = text.Split('\n');
                    for (int i = 0; i < parts.Length; i++)
                    {
                        var line = parts[i];
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        Enqueue(line);
                    }
                }
                else
                {
                    // Split on custom EOM token
                    var parts = text.Split(new[] { eomToken }, StringSplitOptions.None);
                    for (int i = 0; i < parts.Length; i++)
                    {
                        var msg = parts[i];
                        if (string.IsNullOrWhiteSpace(msg)) continue;
                        Enqueue(msg);
                    }
                }
            }
        }
        finally
        {
            open = false;
            try { server.Close(); } catch { }
            log("[UDP] Listener stopped");
        }
    }

    private void Enqueue(string msg)
    {
        // Bounded queue: drop oldest if over capacity
        while (inbox.Count >= maxMessageBufferSize && inbox.TryDequeue(out _)) { }
        inbox.Enqueue(msg);

        // log($"[UDP] ({inbox.Count}) {msg}");
        if (inbox.Count >= maxMessageBufferSize && !suppressWarnings)
            log("[UDP] Buffer at capacity; dropping oldest messages.");
    }

    public void Dispose()
    {
        Disconnect();
    }

    public int Broadcast(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var bytes = Encoding.UTF8.GetBytes(text);
        int sent = 0;

        foreach (var ep in _clients.Values)
        {
            try
            {
                server.Send(bytes, bytes.Length, ep);
                sent++;
            }
            catch
            {
                // If send fails, drop the client so we don’t keep retrying
                var key = $"{ep.Address}:{ep.Port}";
                _clients.TryRemove(key, out _);
            }
        }
        return sent;
    }

}