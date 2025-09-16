using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

class Program
{
    const int PORT = 52733;
    static readonly Encoding Utf8 = new UTF8Encoding(false);

    // clientId -> endpoint
    static readonly ConcurrentDictionary<string, ServerClientState> clients = new();
    static Task SendLineAsync(UdpClient udp, IPEndPoint ep, string line) =>
    udp.SendAsync(Utf8.GetBytes(line + "\n"), line.Length + 1, ep);

    static async Task Main(string[] args)
    {
        int port = args.Length > 0 && int.TryParse(args[0], out var p) ? p : PORT;
        using var udp = new UdpClient(port);
        Console.WriteLine($"[Server] Listening on UDP {port} (0.0.0.0)");
        clientIPs = new ConcurrentDictionary<string, int>();
        clients = new ConcurrentDictionary<int, ClientState>();

        var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (s, e) => { e.Cancel = true; cts.Cancel(); };

        var recvTask = Task.Run(() => ReceiveLoopAsync(udp, cts.Token));
        var cliTask = Task.Run(() => ConsoleLoop(cts));

        await Task.WhenAny(recvTask, cliTask);
        cts.Cancel();
        try { await Task.WhenAll(recvTask, cliTask); } catch { }
        Console.WriteLine("[Server] Bye.");
    }

    static async Task ReceiveLoopAsync(UdpClient udp, CancellationToken token)
    {
        // background pruning
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                PruneStale(TimeSpan.FromSeconds(10));
                await Task.Delay(2000, token).ConfigureAwait(false);
            }
        }, token);

        while (!token.IsCancellationRequested)
        {
            try
            {
                var result = await udp.ReceiveAsync(token).ConfigureAwait(false);
                var ep = result.RemoteEndPoint;
                var buf = result.Buffer;
                var text = Utf8.GetString(buf, 0, buf.Length);

                // Handle each line in the datagram
                var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var line in lines)
                {
                    // Expect either:
                    //   "JOIN|<obj_name>"  or
                    //   "LEAVE" or
                    //   "MOVE|pointIdx|x|y|z"
                    if (line.StartsWith("JOIN|") && clientIPs.TryAdd(ep.ToString(), clients.Count + 1))
                    {
                        int newId = clientIPs[ep.ToString()];
                        string objName = line.Substring(5);
                        var cs = new ServerClientState(newId, ep);
                        clients[ep] = cs;
                        Console.WriteLine($"[Server] Client {newId} joined from {ep}");
                        await SendLineAsync(udp, ep, $"ID|{newId}").ConfigureAwait(false);
                        line.Append($"|{objName}");
                    }
                    else if (line == "LEAVE")
                    {
                        if (clients.TryRemove(ep.ToString(), out var cs))
                        {
                            Console.WriteLine($"[Server] Client {cs.id} left ({ep})");
                        }
                    }
                    else if (line.StartsWith("MOVE|"))
                    {
                        handleMove(line, 5);
                    }
                    else
                    {
                        // unknown command; ignore
                        continue;
                    }

                    broadcastLine(line);
                }

            }
            catch (OperationCanceledException) { break; }
            catch (SocketException se) when (se.SocketErrorCode == SocketError.Interrupted) { break; }
            catch (Exception ex)
            {
                Console.WriteLine("[Server] recv error: " + ex.Message);
            }
        }
    }
    void HandleMove(string line, int start)
    {
        // MOVE|pointIdx|x|y|z
        // This says what point has moved where for a given client (determined by source IP/port)
        var parts = line.Substring(start).Split('|');
        if (parts.Length < 4) return;
        if (!int.TryParse(parts[0], out int idx) || (uint)idx >= LANDMARK_COUNT) return;

        if (clients.TryGetValue(clientId, out var st))
        {
            if (!int.TryParse(parts[1], out int idx) || (uint)idx >= LANDMARK_COUNT) return;
            float x = float.Parse(parts[2], CultureInfo.InvariantCulture);
            float y = float.Parse(parts[3], CultureInfo.InvariantCulture);
            float z = float.Parse(parts[4], CultureInfo.InvariantCulture);

            // convert to your Unity units
            st.body.localPositionTargets[idx] = new Vector3(x, y, z) * multiplier;
            st.lastSeen = Time.realtimeSinceStartupAsDouble;
        }
        else
        {
            // unknown client; ignore
        }
    }

    static void PruneStale(TimeSpan ttl)
    {
        var now = DateTime.UtcNow;
        var staleKeys = new List<string>();
        foreach (var kv in lastSeen)
            if (now - kv.Value > ttl) staleKeys.Add(kv.Key);

        if (staleKeys.Count == 0) return;

        var deadIds = new List<int>();
        foreach (var key in staleKeys)
        {
            lastSeen.TryRemove(key, out _);
            // remove any client mapped to this endpoint
            foreach (var kv in clients)
            {
                var epKey = $"{kv.Value.Address}:{kv.Value.Port}";
                if (epKey == key) deadIds.Add(kv.Key);
            }
        }
        foreach (var id in deadIds) clients.TryRemove(id, out _);

        if (deadIds.Count > 0)
            Console.WriteLine($"[Server] Pruned {deadIds.Count} client(s).");
    }

    public void BroadcastLine(string line)
    {
        if (string.IsNullOrEmpty(line) || udp == null) return;

        byte[] bytes = Encoding.UTF8.GetBytes(line + "\n"); // append newline for consistency

        foreach (var kv in clients)
        {
            var client = kv.Value;
            var ep = clientIPs[kv.Key.ToString()];
            try
            {
                udp.Send(bytes, bytes.Length, ep);
            }
            catch (SocketException se)
            {
                UnityEngine.Debug.LogWarning($"[Server] Failed to send to {ep}: {se.SocketErrorCode}");
            }
        }
    }

    static void ConsoleLoop(CancellationTokenSource cts)
    {
        Console.WriteLine("[Server] Commands: 'list', 'quit'");
        while (!cts.IsCancellationRequested)
        {
            var cmd = Console.ReadLine();
            if (cmd == null) break;
            cmd = cmd.Trim().ToLowerInvariant();
            if (cmd == "quit" || cmd == "exit") { cts.Cancel(); break; }
            if (cmd == "list")
            {
                Console.WriteLine($"[Server] {clients.Count} client(s):");
                foreach (var kv in clients)
                    Console.WriteLine($"  id={kv.Key} ep={kv.Value}");
            }
        }
    }
}
