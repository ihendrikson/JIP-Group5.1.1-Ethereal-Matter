using System;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Concurrent;


[DefaultExecutionOrder(-1)]
public class ClientUDP : MonoBehaviour

{
    public bool IsRunning => udpRecv != null;
    public bool IsJoined => ownId != 0;

    TaskCompletionSource<bool> _joinTcs;

    [Header("Network")]
    private string serverIp = "127.0.0.1";
    private int serverPort = 52733;
    private int listenPort = 0;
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

    readonly Dictionary<int, Client.ClientState> clients = new();

    // networking
    UdpClient udpRecv;
    IPEndPoint serverEP;
    CancellationTokenSource cts;
    Task recvTask;

    // parsing helpers
    static readonly Encoding Utf8 = new UTF8Encoding(false);
    static readonly CultureInfo CI = CultureInfo.InvariantCulture;

    // Main-thread work queue (background thread enqueues, Update dequeues)
    readonly Queue<Action> mainThreadActions = new();
    readonly object mtLock = new object();
    Client.ClientState me;
    public GameObject mePrefab;
    public GameObject cam;

    public async Task<bool> StartClient(string ip, int port, int timeoutMs = 5000)
    {
        if (IsRunning) return IsJoined;

        // parse & set endpoints
        serverIp = ip;
        serverPort = port;

        try
        {
            serverEP = new IPEndPoint(IPAddress.Parse(serverIp), serverPort);

            cts = new CancellationTokenSource();
            udpRecv = new UdpClient(new IPEndPoint(IPAddress.Any, listenPort));
            udpRecv.Client.ReceiveBufferSize = 1 << 20;
            udpRecv.Client.SendBufferSize = 1 << 20;

            udpRecv.Connect(serverEP);

            _joinTcs = new TaskCompletionSource<bool>();
            recvTask = Task.Run(() => ReceiveLoopAsync(cts.Token), cts.Token);

            // Handshake: send HELLO every 500ms until ID arrives or timeout
            float deadline = Time.realtimeSinceStartup + (timeoutMs / 1000f);
            while (Time.realtimeSinceStartup < deadline && !_joinTcs.Task.IsCompleted && !cts.IsCancellationRequested)
            {
                SendLine("HELLO SERVER");
                await Task.Delay(500);
            }

            // If receive loop set the TCS already, await it; else, mark timeout
            if (!_joinTcs.Task.IsCompleted)
            {
                _joinTcs.TrySetResult(false);
            }

            bool ok = await _joinTcs.Task;
            if (!ok)
            {
                await StopClient(false);
            }
            return ok;
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[Client] Start failed: {ex.Message}");
            await StopClient(false);
            return false;
        }
    }

    public async Task StopClient(bool sendLeave = true)
    {
        try
        {
            if (sendLeave && udpRecv != null && ownId != 0)
                SendLine("LEAVE");
        }
        catch { }

        try { cts?.Cancel(); } catch { }
        try { udpRecv?.Close(); } catch { }
        try { udpRecv?.Dispose(); } catch { }

        udpRecv = null;
        cts = null;
        ownId = 0;

        // let the receive task unwind
        await Task.Yield();
    }
    
    void EnqueueOnMainThread(Action a) { lock (mtLock) mainThreadActions.Enqueue(a); }
    void OnApplicationQuit() => Shutdown();
    void OnDestroy() => Shutdown();

    void Shutdown()
    {

        if (cts == null) return;
        try { cts.Cancel(); } catch { }
        try { udpRecv?.Close(); } catch { }
        try { udpRecv?.Dispose(); } catch { }
        cts.Dispose();
        cts = null;
    }

    public void SendLine(string line)
    {
        line += "\n";
        Debug.Log("Sending: " + line);
        byte[] data = Encoding.UTF8.GetBytes(line);
        udpRecv.Send(data, data.Length);
        Debug.Log("Sent: " + line);
    }

    void Update()
    {
        lock (mtLock)
            while (mainThreadActions.Count > 0) mainThreadActions.Dequeue()?.Invoke();
    }


    async Task ReceiveLoopAsync(CancellationToken token)
    {
        // When the token is cancelled, close the socket to break ReceiveAsync
        using (token.Register(() =>
        {
            try { udpRecv.Close(); } catch { /* ignore */ }
        }))
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    UdpReceiveResult res;
                    try { res = await udpRecv.ReceiveAsync().ConfigureAwait(false); }
                    catch (ObjectDisposedException) { break; }
                    catch (SocketException) { break; }

                    var text = Encoding.UTF8.GetString(res.Buffer);
                    Debug.Log($"[Client] RX from {res.RemoteEndPoint}: {text.Trim()}");

                    foreach (var line in text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                        HandleLine(line);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[Client] receive loop error: " + ex.Message);
            }
        }
    }

    void makeNewClient(int id, Vector3 spawn=default)
    {
        // Create Banana Man
        GameObject character = UnityEngine.Object.Instantiate(
            mePrefab,
            spawn == default ? new Vector3(UnityEngine.Random.Range(-10000f, 10000f), 0f, -10000f) : spawn,
            Quaternion.identity
        );
        character.name = $"Avatar_{id}";
        character.transform.localScale = new Vector3(100f, 100f, 100f);
        character.transform.rotation = Quaternion.Euler(0f, 180f, 0f); // Face the camera
        Body b = new Body(id, character, landmarkPrefab, linePrefab, landmarkScale, enableHead ? headPrefab : null);
        var avatar = character.GetComponent<Avatar>() ?? character.GetComponentInChildren<Avatar>();
        if (avatar != null)
        {
            avatar.body = b;
        }
        cam = GameObject.Find("Camera_traveling");
        if (cam != null)
        {
            cam.transform.position = character.transform.position + new Vector3(0, 10, -10);
            cam.transform.LookAt(character.transform);
        }
        me = new Client.ClientState(id, b);
        clients[id] = me;
    }

    void HandleLine(string line)
    {
        int sep = line.IndexOf('|');
        if (sep <= 0) return;
        var head = line.Substring(0, sep);

        if (head == "ID")
        {
            // ID|<id>
            // our own id, assigned by server
            ownId = int.Parse(line.Substring(sep + 1));
            Debug.Log($"Received ID {ownId} from server");
            _joinTcs?.TrySetResult(true);
            return;
        }
        else if (head == "SPAWN")
        {
            // SPAWN|<id>|<x>|<y>|<z>
            var parts = line.Substring(sep + 1).Split('|');
            if (parts.Length < 4) return;
            if (!int.TryParse(parts[0], out int id)) return;

            if (!float.TryParse(parts[1], NumberStyles.Float, CI, out float x)) return;
            if (!float.TryParse(parts[2], NumberStyles.Float, CI, out float y)) return;
            if (!float.TryParse(parts[3], NumberStyles.Float, CI, out float z)) return;

            EnqueueOnMainThread(() => makeNewClient(id, spawn: new Vector3(x, y, z)));
            return;
        }
        else if (head == "DESPAWN")
        {
            // DESPAWN|<id>
            int id = int.Parse(line.Substring(sep + 1));
            EnqueueOnMainThread(() => Despawn(id));
            return;
        }
        else if (head == "JOINED")
        {
            // JOINED|<id>|<obj_name>
            // a new client joined
            int id = int.Parse(line.Substring(sep + 1));
            string gameObjectName = line.Substring(line.IndexOf('|', sep + 1) + 1);
            if (clients.ContainsKey(id) || id == ownId) return; // already known
            EnqueueOnMainThread(() => makeNewClient(id));
            return;
            // Transform gameObj = new GameObject(gameObjectName).transform;
            // Body b = new Body(gameObj, landmarkPrefab, linePrefab, landmarkScale, enableHead ? headPrefab : null);
            // clients[id] = new Client.ClientState(id, b);
        }
        // else if (head == "LEAVE")
        // {
        //     // LEAVE|<id>
        //     int id = int.Parse(line.Substring(sep + 1));
        //     clients.Remove(id);
        //     mainThreadActions.Enqueue(() => Despawn(id));
        //     break;
        // }
        // else if (head == "MOVE")
        // {
        //     // MOVE|id|idx|x|y|z
        //     var parts = line.Substring(sep + 1).Split('|');
        //     if (parts.Length < 5) return;
        //     if (!int.TryParse(parts[0], out int id)) return;
        //     if (id == clientId) return; // ignore our own echoed frames

        //     if (!int.TryParse(parts[1], out int idx) || (uint)idx >= LANDMARK_COUNT) return;
        //     if (!float.TryParse(parts[2], NumberStyles.Float, CI, out float x)) return;
        //     if (!float.TryParse(parts[3], NumberStyles.Float, CI, out float y)) return;
        //     if (!float.TryParse(parts[4], NumberStyles.Float, CI, out float z)) return;

        //     if (!clients.TryGetValue(id, out var foreignClient))
        //     {
        //         return; // unknown client
        //     }

        //     foreignClient.body.Update(idx, new Vector3(x, y, z));
        // }
    }

    void Despawn(in int clientId)
    {
        if (clients.TryGetValue(clientId, out var go))
        {
            UnityEngine.Object.Destroy(go.body.parent.gameObject);
            clients.Remove(clientId);
        }
    }
}