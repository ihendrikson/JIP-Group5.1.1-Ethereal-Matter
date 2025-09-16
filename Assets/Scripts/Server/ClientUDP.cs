// Assets/Scripts/UdpPoseClient.cs
using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using System.Collections.Generic;

[DefaultExecutionOrder(-1)]
public class ClientUDP : MonoBehavior {
    [Header("Network")]
    public string serverIp = "127.0.0.1";
    public int serverPort = 52733;
    public int listenPort = 0;               // 0 = auto (OS picks an ephemeral port)
    public int ownId;

    [Header("Bodies")]
    public Transform othersParent;
    public GameObject landmarkPrefab;
    public GameObject linePrefab;
    public GameObject headPrefab;
    public bool enableHead = false;
    public float landmarkScale = 1f;
    public float followSpeed = 50f;
    public float multiplier = 10f;             // convert incoming units to Unity units

    public const int LANDMARK_COUNT = 33;

    // assigned by server via ID|<id>
    public int clientId { get; private set; } = 0;

    readonly Dictionary<int, ClientState> clients = new();

    // networking
    UdpClient udpRecv;
    IPEndPoint serverEP;
    CancellationTokenSource cts;
    Task recvTask;

    // parsing helpers
    static readonly Encoding Utf8 = new UTF8Encoding(false);
    static readonly CultureInfo CI = CultureInfo.InvariantCulture;

    void Start()
    {
        serverEP = new IPEndPoint(IPAddress.Parse(serverIp), serverPort);
        cts = new CancellationTokenSource();
        udpRecv = new UdpClient(new IPEndPoint(IPAddress.Any, listenPort));
        udpRecv.Client.ReceiveBufferSize = 1 << 20;

        recvTask = Task.Run(() => ReceiveLoopAsync(cts.Token), cts.Token);
        SendLine("JOIN|" + gameObject.name);
    }

    void OnDisable()
    {
        try { cts?.Cancel(); } catch { }
        try { udpRecv?.Close(); } catch { }
        cts = null; udpRecv = null; recvTask = null;
    }

    async Task ReceiveLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                UdpReceiveResult res;
                try { res = await udpRecv.ReceiveAsync(token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }

                var text = Utf8.GetString(res.Buffer, 0, res.Buffer.Length);
                var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);

                // handle each line (thread: background) — push work to main thread via UnityMainThread if needed
                foreach (var line in lines)
                    HandleLine(line);
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[PoseClientReceiver] receive loop error: " + ex.Message);
        }
    }

    void HandleLine(string line)
    {
        int sep = line.IndexOf('|');
        if (sep <= 0) return;
        var head = line.Substring(0, sep);

        if (head == "ID")
        {
            // ID|<id>
            ownId = int.Parse(line.Substring(sep + 1));
        }
        else if (head == "JOIN")
        {
            // JOIN|<id>|<obj_name>
            int id = int.Parse(line.Substring(sep + 1));
            string gameObjectName = line.Substring(line.IndexOf('|', sep + 1) + 1);
            if (clients.ContainsKey(id) || id == ownId) return; // already known or ourselves
            Transform gameObj = new GameObject(gameObjectName).transform;
            Body b = Body(gameObj, landmarkPrefab, linePrefab, landmarkScale, enableHead?headPrefab:null);
            clients[id] = new ClientState(id, b);
        }
        else if (head == "LEAVE")
        {
            // LEAVE|<id>
            int id = int.Parse(line.Substring(sep + 1));
            clients.Remove(id);
        }
        else if (head == "MOVE")
        {
            // MOVE|id|idx|x|y|z
            var parts = line.Substring(sep + 1).Split('|');
            if (parts.Length < 5) return;
            if (!int.TryParse(parts[0], out int id)) return;
            if (id == clientId) return; // ignore our own echoed frames

            if (!int.TryParse(parts[1], out int idx) || (uint)idx >= LANDMARK_COUNT) return;
            if (!float.TryParse(parts[2], NumberStyles.Float, CI, out float x)) return;
            if (!float.TryParse(parts[3], NumberStyles.Float, CI, out float y)) return;
            if (!float.TryParse(parts[4], NumberStyles.Float, CI, out float z)) return;

            if (!clients.TryGetValue(id, out var foreignClient))
            {
                return; // unknown client
            }

            foreignClient.body.Update(idx, new Vector3(x, y, z));
            foreignClient.lastSeen = Time.realtimeSinceStartupAsDouble;
        }
    }
}