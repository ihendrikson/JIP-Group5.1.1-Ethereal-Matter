using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ServerClientState;
using System.Numerics;

class Program
{
    const int PORT = 52733;
    static readonly Encoding Utf8 = new UTF8Encoding(false);
    static int _nextId = 0;
    static int MAX_AGE = 100;

    // clientId -> endpoint
    static ConcurrentDictionary<IPEndPoint, ServerClientState.ServerClientState> clients = new();
    public static async Task Main(string[] args)
    {
        // resolve host -> local IPv4
        string hostName = Dns.GetHostName();
        string localIP = Dns.GetHostEntry(hostName)
            .AddressList
            .FirstOrDefault(ip => ip.AddressFamily == AddressFamily.InterNetwork)?
            .ToString() ?? "127.0.0.1";

        int port = args.Length > 0 && int.TryParse(args[0], out var p) ? p : PORT;

        using var udp = new UdpClient(port);

        Console.WriteLine($"[Server] Listening on UDP {localIP}:{port}");

        var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (s, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
            try { udp.Close(); } catch { }
        };

        var recvTask = Task.Run(() => ReceiveLoopAsync(udp, cts.Token));
        var cliTask = Task.Run(() => ConsoleLoop(cts));

        await Task.WhenAny(recvTask, cliTask);
        cts.Cancel();
        try { udp.Close(); } catch { }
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
                PruneStale();
                await Task.Delay(2000, token).ConfigureAwait(false);
            }
        }, token);

        // If your target doesn't support ReceiveAsync(token), remove the token and cancel by closing the socket.
        while (!token.IsCancellationRequested)
        {
            try
            {
                var result = await udp.ReceiveAsync();
                var ep = result.RemoteEndPoint;
                var text = Utf8.GetString(result.Buffer, 0, result.Buffer.Length);

                // Split datagram into logical lines
                var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);

                foreach (var raw in lines)
                {
                    var line = raw.Trim();

                    // 1) First-contact handshake
                    if (line.Equals("HELLO SERVER", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!clients.TryGetValue(ep, out var state))
                        {
                            int newId = Interlocked.Increment(ref _nextId);
                            state = new ServerClientState.ServerClientState(newId, ep);
                            clients[ep] = state;

                            Console.WriteLine($"[Server] Client {newId} joined from {ep}");

                            // Tell this client its id, and let everyone know it joined
                            await SendLineAsync(udp, ep, $"ID|{newId}").ConfigureAwait(false);
                            await BroadcastLineAsync(udp, $"JOIN|{newId}", exclude: ep).ConfigureAwait(false);
                        }
                        else
                        {
                            // Already known: re-send ID in case client re-HELLOs
                            await SendLineAsync(udp, ep, $"ID|{state.id}").ConfigureAwait(false);
                        }

                        clients[ep].Touch();
                        continue;
                    }

                    // 2) Everything else requires a known client
                    if (!clients.TryGetValue(ep, out var known))
                    {
                        // Optionally nudge unknown clients to handshake
                        await SendLineAsync(udp, ep, "ERROR|HELLO_REQUIRED").ConfigureAwait(false);
                        continue;
                    }

                    known.Touch();

                    // 3) Handle protocol commands
                    if (line.Equals("LEAVE", StringComparison.OrdinalIgnoreCase))
                    {
                        if (clients.TryRemove(ep, out var cs))
                        {
                            Console.WriteLine($"[Server] Client {cs.id} left ({ep})");
                            await BroadcastLineAsync(udp, $"LEFT|{cs.id}", exclude: ep).ConfigureAwait(false);
                        }
                        continue;
                    }
                    else if (line.StartsWith("JOIN|", StringComparison.OrdinalIgnoreCase))
                    {
                        // Legacy support if you still send JOIN with a name after HELLO
                        string gameObjectName = line.Length > 5 ? line.Substring(5) : "";
                        await SendLineAsync(udp, ep, $"ID|{known.id}").ConfigureAwait(false);

                        // Broadcast the join with name + id (optional)
                        var broadcast = $"JOIN|{gameObjectName}|id={known.id}";
                        await BroadcastLineAsync(udp, broadcast).ConfigureAwait(false);
                    }
                    else if (line.StartsWith("MOVE|", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!HandleMove(line, known, out var response))
                            continue;

                        if (response is not null)
                            await SendLineAsync(udp, ep, response).ConfigureAwait(false);

                        await BroadcastLineAsync(udp, line).ConfigureAwait(false);
                    }
                    else
                    {
                        // Unknown command from known client — ignore or log
                        Console.WriteLine($"[Server] Unknown: {line}");
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch (SocketException se) when (se.SocketErrorCode == SocketError.OperationAborted || se.SocketErrorCode == SocketError.Interrupted) { break; }
            catch (Exception ex)
            {
                Console.WriteLine("[Server] recv error: " + ex.Message);
            }
        }
    }

    static bool HandleMove(string line, ServerClientState.ServerClientState state, out string? response)
    {
        response = null;
        var parts = line.Split('|');
        if (parts.Length != 5) return false;

        if (!int.TryParse(parts[1], out var idx)) return false;
        if (!float.TryParse(parts[2], out var x)) return false;
        if (!float.TryParse(parts[3], out var y)) return false;
        if (!float.TryParse(parts[4], out var z)) return false;

        // Here you could update state-specific data (e.g., last known position per idx)
        state.Touch();
        // Build an ack if you want
        response = $"MOVE|{state.id}|{idx}|{x}|{y}|{z}";
        return true;
    }

    static async Task SendLineAsync(UdpClient udp, IPEndPoint ep, string line)
    {
        Console.WriteLine($"[Server] To {ep}: {line}");
        var bytes = Utf8.GetBytes(line + "\n");
        await udp.SendAsync(bytes, bytes.Length, ep);
    }

    static async Task BroadcastLineAsync(UdpClient udp, string line, IPEndPoint? exclude = null)
    {
        var bytes = Utf8.GetBytes(line + "\n");
        foreach (var kvp in clients)
        {
            if (exclude is not null && kvp.Key.Equals(exclude)) continue;
            try { await udp.SendAsync(bytes, bytes.Length, kvp.Key); }
            catch { /* ignore per-client send errors */ }
        }
    }

    static void PruneStale()
    {
        var cutoff = DateTime.UtcNow - TimeSpan.FromSeconds(MAX_AGE);
        foreach (var kvp in clients)
        {
            if (kvp.Value.lastSeen < cutoff)
            {
                if (clients.TryRemove(kvp.Key, out var removed))
                {
                    Console.WriteLine($"[Server] Pruned client {removed.id} ({kvp.Key})");
                }
            }
        }
    }

    static void ConsoleLoop(CancellationTokenSource cts)
    {
        Console.WriteLine("[Console] Type 'list', 'kick <id>', or 'quit'.");
        while (!cts.IsCancellationRequested)
        {
            var line = Console.ReadLine();
            if (line is null) continue;

            if (line.Equals("quit", StringComparison.OrdinalIgnoreCase))
            {
                cts.Cancel();
                break;
            }
            else if (line.Equals("list", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var kvp in clients)
                    Console.WriteLine($" - {kvp.Value.id} @ {kvp.Key}");
            }
            else if (line.StartsWith("kick ", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(line.Substring(5), out var id))
                {
                    foreach (var kvp in clients)
                    {
                        if (kvp.Value.id == id)
                        {
                            clients.TryRemove(kvp.Key, out _);
                            Console.WriteLine($"[Console] Kicked {id}");
                            break;
                        }
                    }
                }
            }
        }
    }
}
