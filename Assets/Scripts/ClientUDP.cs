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

    void Start()
    {
        serverEP = new IPEndPoint(IPAddress.Parse(serverIp), serverPort);
        cts = new CancellationTokenSource();
        udpRecv = new UdpClient(new IPEndPoint(IPAddress.Any, listenPort));
        udpRecv.Client.ReceiveBufferSize = 1 << 20;
        udpRecv.Client.SendBufferSize = 1 << 20;

        udpRecv.Connect(serverEP);
        SendLine("HELLO SERVER");
        recvTask = Task.Run(() => ReceiveLoopAsync(cts.Token), cts.Token);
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

    void makeNewClient(int id)
    {
        // Create Banana Man
        GameObject character = UnityEngine.Object.Instantiate(
            mePrefab,
            new Vector3(0f, 200f, -12000f),
            Quaternion.identity
        );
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
            EnqueueOnMainThread(() => makeNewClient(ownId));
        }
        // else if (head == "JOIN")
        // {
        //     // JOIN|<id>|<obj_name>
        //     // a new client joined
        //     int id = int.Parse(line.Substring(sep + 1));
        //     string gameObjectName = line.Substring(line.IndexOf('|', sep + 1) + 1);
        //     if (clients.ContainsKey(id) || id == ownId) return; // already known
        //     Transform gameObj = new GameObject(gameObjectName).transform;
        //     Body b = new Body(gameObj, landmarkPrefab, linePrefab, landmarkScale, enableHead ? headPrefab : null);
        //     clients[id] = new Client.ClientState(id, b);
        // }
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