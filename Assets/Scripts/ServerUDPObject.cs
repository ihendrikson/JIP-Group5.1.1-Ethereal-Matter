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
using System.Linq;

public class ServerUDPObject
{
    static readonly Encoding Utf8 = new UTF8Encoding(false);
    static readonly CultureInfo CI = CultureInfo.InvariantCulture;
    public string LocalIp { get; private set; } = "127.0.0.1";
    public int Port { get; private set; }
    public bool IsRunning { get; private set; }

    public event Action? Started;
    public event Action? Stopped;
    public event Action<Exception>? StartFailed;
    public event Action<int, IPEndPoint>? ClientJoined;
    public event Action<int, IPEndPoint>? ClientLeft;

    UdpClient? _udp;
    CancellationTokenSource? _cts;

    const int MAX_AGE = 100; // seconds
    // clientId -> endpoint
    static ConcurrentDictionary<IPEndPoint, ServerClientState.ServerClientState> clients = new();
    static int _nextId = 0;

    public Task<bool> StartAsync(int port)
    {
        if (IsRunning) return Task.FromResult(true);

        try
        {
            Port = port;

            // Pick first IPv4
            var addrs = Dns.GetHostEntry(Dns.GetHostName()).AddressList;
            for (int i = 0; i < addrs.Length; i++)
                if (addrs[i].AddressFamily == AddressFamily.InterNetwork)
                { LocalIp = addrs[i].ToString(); break; }

            _cts = new CancellationTokenSource();
            _udp = new UdpClient(Port);      // will throw if port is in use

            IsRunning = true;
            Started?.Invoke();

            // fire-and-forget the loop
            _ = Task.Run(() => ReceiveLoopAsync(_udp, _cts.Token), _cts.Token);

            return Task.FromResult(true);
        }
        catch (Exception ex)
        {
            StartFailed?.Invoke(ex);
            // ensure cleanup
            try { _cts?.Cancel(); } catch { }
            try { _udp?.Close(); } catch { }
            _cts = null; _udp = null; IsRunning = false;
            return Task.FromResult(false);
        }
    }

    public async Task StopAsync()
    {
        if (!IsRunning) return;
        IsRunning = false;
        try { _cts?.Cancel(); } catch { }
        try { _udp?.Close(); } catch { }
        _cts = null; _udp = null;
        Stopped?.Invoke();
        await Task.Yield();
    }

    async Task ReceiveLoopAsync(UdpClient udp, CancellationToken token)
    {
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                PruneStale(udp);
                await Task.Delay(2000, token).ConfigureAwait(false);
            }
        }, token);
        while (!token.IsCancellationRequested)
        {
            try
            {
                var res = await udp.ReceiveAsync();
                var ep = res.RemoteEndPoint;
                var txt = Utf8.GetString(res.Buffer);
                // Split datagram into logical lines
                var lines = txt.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);

                foreach (var raw in lines)
                {
                    var line = raw.Trim();

                    // Handshake: "HELLO SERVER"
                    if (line.Equals("HELLO SERVER", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!clients.TryGetValue(ep, out var state))
                        {
                            int newId = Interlocked.Increment(ref _nextId);
                            state = new ServerClientState.ServerClientState(newId, ep);
                            clients[ep] = state;

                            // notify listeners
                            ClientJoined?.Invoke(newId, ep);
                            await SendLineAsync(udp, ep, $"ID|{state.id}").ConfigureAwait(false);
                            await BroadcastLineAsync(udp, $"JOINED|{state.id}", exclude: ep).ConfigureAwait(false);
                            var (sx, sy, sz) = GetSpawnPoint(newId);
                            string spawn = $"SPAWN|{newId}|{sx.ToString(CI)}|{sy.ToString(CI)}|{sz.ToString(CI)}";
                            await BroadcastLineAsync(udp, spawn).ConfigureAwait(false);
                        }
                        continue;
                    }
                }
            }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { break; }
            catch { /* ignore loop errors */ }
        }
    }

    static async void PruneStale(UdpClient udp)
    {
        var cutoff = DateTime.UtcNow - TimeSpan.FromSeconds(MAX_AGE);
        foreach (var kvp in clients)
        {
            if (kvp.Value.lastSeen < cutoff)
            {
                if (clients.TryRemove(kvp.Key, out var removed))
                {
                    Console.WriteLine($"[Server] Pruned client {removed.id} ({kvp.Key})");
                    await BroadcastLineAsync(udp, $"DESPAWN|{removed.id}").ConfigureAwait(false);
                }
            }
        }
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

    static (float x, float y, float z) GetSpawnPoint(int id) => (id * 100f, 0f, 0f);
}
