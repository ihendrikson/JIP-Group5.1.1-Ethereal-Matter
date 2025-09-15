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
public class UdpPoseClient : MonoBehaviour
{
    [Header("UDP Listen")]
    [Tooltip("Local IP to bind (0.0.0.0 = any, 127.0.0.1 = localhost only).")]
    public string serverIp = "0.0.0.0";
    [Tooltip("UDP port to receive on (must match sender).")]
    public int serverPort = 52733;

    [Header("ID")]
    public int clientId;
    public GameObject landmarkPrefab;
    public float landmarkScale = 1f;

    [Header("Motion")]
    public float multiplier = 10f;         // scale incoming coords to Unity units
    public float maxSpeed = 50f;           // units/sec cap

    public const int LANDMARK_COUNT = 33;
    public const int LINES_COUNT = 11;
    UdpClient udpSend;
    IPEndPoint serverEP;
    float _nextSendAt;
    readonly StringBuilder _sb = new StringBuilder(2048);

    // ---------- internals ----------
    private struct Accum { public Vector3 sum; public int count; }

    private readonly Encoding Utf8 = new UTF8Encoding(false);
    private ConcurrentQueue<(int clientId, int idx, float x, float y, float z)> inbox =
        new ConcurrentQueue<(int clientId, int idx, float x, float y, float z)>();

    // private Accum[] buffers = new Accum[LANDMARK_COUNT];
    // private Vector3[] targets = new Vector3[LANDMARK_COUNT];
    // private Transform[] points = new Transform[LANDMARK_COUNT];

    private CancellationTokenSource cts;
    private Task recvTask;
    private UdpClient udp; // keep a field so we can Close() it to stop Receive()
    public Body body;

    class ClientState
    {
        public int id;
        public double lastSeen; // realtimeSinceStartup
        public Body body;
    }

    private Dictionary<int, ClientState> clients;
    void Start()
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;

        StartClient();
    }

    void OnDisable() => StopClient();

    // ---------- networking (UDP receiver) ----------
    void StartClient()
    {
        StopClient(); // in case
        cts = new CancellationTokenSource();
        clientId = ClientIdUtil.GetOrCreate();

        recvTask = Task.Run(() => ReceiveLoop(cts.Token), cts.Token);
        udpSend = new UdpClient();
        serverEP = new IPEndPoint(IPAddress.Parse(serverIp), serverPort);
        _nextSendAt = 0f;
        clients = new Dictionary<int, ClientState>();
    }

    void StopClient()
    {
        try { cts?.Cancel(); } catch { }
        cts = null;

        try { udp?.Close(); } catch { }
        udp = null;

        try { udpSend?.Close(); } catch { }
        udpSend = null;

        recvTask = null;
    }

    void Update()
    {
        while (inbox.TryDequeue(out var s))
        {
            int msgClientId = s.clientId;
            if (msgClientId == clientId) continue; // ignore our own

            if ((uint)s.idx >= LANDMARK_COUNT) continue;

            if (!clients.TryGetValue(msgClientId, out var st))
            {
                st = new ClientState
                {
                    id = msgClientId,
                    lastSeen = Time.realtimeSinceStartupAsDouble
                };
                clients[msgClientId] = st;

            }

            foreignClient = clients[msgClientId];
            UpdateBody(foreignClient.body);
        }

    }

    private void UpdateBody(Body b)
    {
        for (int i = 0; i < LANDMARK_COUNT; ++i)
        {
            //if (b.positionsBuffer[i].accumulatedValuesCount < samplesForPose)
            //    continue;

            //b.localPositionTargets[i] = b.positionsBuffer[i].value / (float)b.positionsBuffer[i].accumulatedValuesCount * multiplier;
            //b.positionsBuffer[i] = new AccumulatedBuffer(Vector3.zero,0);
            b.localPositionTargets[i] = joints[i] * multiplier;
        }

        Vector3 offset = Vector3.zero;
        for (int i = 0; i < LANDMARK_COUNT; ++i)
        {
            Vector3 p = b.localPositionTargets[i] - offset;
            b.instances[i].transform.localPosition = Vector3.MoveTowards(b.instances[i].transform.localPosition, p, Time.deltaTime * maxSpeed);
        }

        virtualNeck.transform.position = (b.instances[(int)Landmark.RIGHT_SHOULDER].transform.position + b.instances[(int)Landmark.LEFT_SHOULDER].transform.position) / 2f;
        virtualHip.transform.position = (b.instances[(int)Landmark.RIGHT_HIP].transform.position + b.instances[(int)Landmark.LEFT_HIP].transform.position) / 2f;

        //b.UpdateLines();
    }

    void ReceiveLoop(CancellationToken token)
    {
        var ip = string.IsNullOrWhiteSpace(serverIp) ? "0.0.0.0" : serverIp;
        var bindEP = new IPEndPoint(IPAddress.Parse(ip), serverPort);

        udp = new UdpClient(bindEP);
        udp.Client.ReceiveBufferSize = 1 << 20;
        udp.Client.ReceiveTimeout = 500;

        var remote = new IPEndPoint(IPAddress.Any, 0);

        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var datagram = udp.Receive(ref remote);
                    var text = Utf8.GetString(datagram, 0, datagram.Length);

                    var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
                    for (int i = 0; i < lines.Length; i++)
                    {
                        var line = lines[i];
                        if (TryParseLine(line, out int cid, out int idx, out float x, out float y, out float z))
                            inbox.Enqueue((cid, idx, x, y, z));
                    }
                }
                catch (SocketException se)
                {
                    if (se.SocketErrorCode == SocketError.TimedOut) continue;
                    if (token.IsCancellationRequested) break;
                    // else just continue loop
                }
                catch (ObjectDisposedException) { break; } // closed in StopClient
                                                           // (other decode errors can be ignored; they'll just loop)
            }
        }
        finally
        {
            try { udp?.Close(); } catch { }
            udp = null;
        }
    }

    static bool TryParseLine(string line, out int clientId, out int idx, out float x, out float y, out float z)
    {
        clientId = 0; idx = 0; x = y = z = 0f;
        var ci = CultureInfo.InvariantCulture;

        int i0 = line.IndexOf('|'); if (i0 <= 0) return false;
        int i1 = line.IndexOf('|', i0 + 1); if (i1 <= i0) return false;
        int i2 = line.IndexOf('|', i1 + 1); if (i2 <= i1) return false;
        int i3 = line.IndexOf('|', i2 + 1); if (i3 <= i2) return false;

        if (!int.TryParse(line.AsSpan(0, i0), NumberStyles.Integer, ci, out clientId)) return false;
        if (!int.TryParse(line.AsSpan(i0 + 1, i1 - i0 - 1), NumberStyles.Integer, ci, out idx)) return false;
        if ((uint)idx >= LANDMARK_COUNT) return false;

        var sx = line.AsSpan(i1 + 1, i2 - i1 - 1);
        var sy = line.AsSpan(i2 + 1, i3 - i2 - 1);
        var sz = line.AsSpan(i3 + 1);

        return float.TryParse(sx, NumberStyles.Float, ci, out x)
            && float.TryParse(sy, NumberStyles.Float, ci, out y)
            && float.TryParse(sz, NumberStyles.Float, ci, out z);
    }


    void SendCurrentFrame()
    {
        if (udpSend == null) return;

        _sb.Length = 0; // clear
        var ci = System.Globalization.CultureInfo.InvariantCulture;

        for (int i = 0; i < LANDMARK_COUNT; i++)
        {
            Vector3 v;

            var t = points[i];
            v = t ? t.localPosition : Vector3.zero;

            if (Mathf.Abs(multiplier) > 1e-6f)
                v /= multiplier;

            _sb.Append(clientId).Append('|')
                .Append(i).Append('|')
                .Append(v.x.ToString(ci)).Append('|')
                .Append(v.y.ToString(ci)).Append('|')
                .Append(v.z.ToString(ci)).Append('\n');
        }

        var bytes = Encoding.UTF8.GetBytes(_sb.ToString());
        try { udpSend.Send(bytes, bytes.Length, serverEP); }
        catch { /* swallow send errors */ }
    }

    public struct AccumulatedBuffer
    {
        public Vector3 value;
        public int accumulatedValuesCount;
        public AccumulatedBuffer(Vector3 v, int ac)
        {
            value = v;
            accumulatedValuesCount = ac;
        }
    }

    public class Body
    {
        public Transform parent;
        public AccumulatedBuffer[] positionsBuffer = new AccumulatedBuffer[LANDMARK_COUNT];
        public Vector3[] localPositionTargets = new Vector3[LANDMARK_COUNT];
        public GameObject[] instances = new GameObject[LANDMARK_COUNT];
        public LineRenderer[] lines = new LineRenderer[LINES_COUNT];

        public bool active;

        public Body(Transform parent, GameObject landmarkPrefab, GameObject linePrefab, float s, GameObject headPrefab)
        {
            this.parent = parent;
            for (int i = 0; i < instances.Length; ++i)
            {
                instances[i] = Instantiate(landmarkPrefab);// GameObject.CreatePrimitive(PrimitiveType.Sphere);
                instances[i].transform.localScale = Vector3.one * s;
                instances[i].transform.parent = parent;
                instances[i].name = ((Landmark)i).ToString();
            }
            for (int i = 0; i < lines.Length; ++i)
            {
                lines[i] = Instantiate(linePrefab).GetComponent<LineRenderer>();
                lines[i].transform.parent = parent;
            }

            if (headPrefab)
            {
                GameObject head = Instantiate(headPrefab);
                head.transform.parent = instances[(int)Landmark.NOSE].transform;
                head.transform.localPosition = headPrefab.transform.position;
                head.transform.localRotation = headPrefab.transform.localRotation;
                head.transform.localScale = headPrefab.transform.localScale;
            }
        }
        public void UpdateLines()
        {
            lines[0].positionCount = 4;
            lines[0].SetPosition(0, Position((Landmark)32));
            lines[0].SetPosition(1, Position((Landmark)30));
            lines[0].SetPosition(2, Position((Landmark)28));
            lines[0].SetPosition(3, Position((Landmark)32));
            lines[1].positionCount = 4;
            lines[1].SetPosition(0, Position((Landmark)31));
            lines[1].SetPosition(1, Position((Landmark)29));
            lines[1].SetPosition(2, Position((Landmark)27));
            lines[1].SetPosition(3, Position((Landmark)31));

            lines[2].positionCount = 3;
            lines[2].SetPosition(0, Position((Landmark)28));
            lines[2].SetPosition(1, Position((Landmark)26));
            lines[2].SetPosition(2, Position((Landmark)24));
            lines[3].positionCount = 3;
            lines[3].SetPosition(0, Position((Landmark)27));
            lines[3].SetPosition(1, Position((Landmark)25));
            lines[3].SetPosition(2, Position((Landmark)23));

            lines[4].positionCount = 5;
            lines[4].SetPosition(0, Position((Landmark)24));
            lines[4].SetPosition(1, Position((Landmark)23));
            lines[4].SetPosition(2, Position((Landmark)11));
            lines[4].SetPosition(3, Position((Landmark)12));
            lines[4].SetPosition(4, Position((Landmark)24));

            lines[5].positionCount = 4;
            lines[5].SetPosition(0, Position((Landmark)12));
            lines[5].SetPosition(1, Position((Landmark)14));
            lines[5].SetPosition(2, Position((Landmark)16));
            lines[5].SetPosition(3, Position((Landmark)22));
            lines[6].positionCount = 4;
            lines[6].SetPosition(0, Position((Landmark)11));
            lines[6].SetPosition(1, Position((Landmark)13));
            lines[6].SetPosition(2, Position((Landmark)15));
            lines[6].SetPosition(3, Position((Landmark)21));

            lines[7].positionCount = 4;
            lines[7].SetPosition(0, Position((Landmark)16));
            lines[7].SetPosition(1, Position((Landmark)18));
            lines[7].SetPosition(2, Position((Landmark)20));
            lines[7].SetPosition(3, Position((Landmark)16));
            lines[8].positionCount = 4;
            lines[8].SetPosition(0, Position((Landmark)15));
            lines[8].SetPosition(1, Position((Landmark)17));
            lines[8].SetPosition(2, Position((Landmark)19));
            lines[8].SetPosition(3, Position((Landmark)15));

            lines[9].positionCount = 2;
            lines[9].SetPosition(0, Position((Landmark)10));
            lines[9].SetPosition(1, Position((Landmark)9));


            lines[10].positionCount = 5;
            lines[10].SetPosition(0, Position((Landmark)8));
            lines[10].SetPosition(1, Position((Landmark)5));
            lines[10].SetPosition(2, Position((Landmark)0));
            lines[10].SetPosition(3, Position((Landmark)2));
            lines[10].SetPosition(4, Position((Landmark)7));
        }

        public Vector3 Direction(Landmark from, Landmark to)
        {
            return (instances[(int)to].transform.position - instances[(int)from].transform.position).normalized;
        }
        public float Distance(Landmark from, Landmark to)
        {
            return (instances[(int)from].transform.position - instances[(int)to].transform.position).magnitude;
        }
        public Vector3 LocalPosition(Landmark Mark)
        {
            return instances[(int)Mark].transform.localPosition;
        }
        public Vector3 Position(Landmark Mark)
        {
            return instances[(int)Mark].transform.position;
        }

    }
}
