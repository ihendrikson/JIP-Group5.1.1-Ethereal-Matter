using UnityEngine;
using System.IO;
public class Body
{
    public static GameObject characterPrefab;
    public const int LANDMARK_COUNT = 33;
    public const int LINES_COUNT = 11;
    public Transform parent;
    public Client.AccumulatedBuffer[] positionsBuffer = new Client.AccumulatedBuffer[LANDMARK_COUNT];
    public Vector3[] localPositionTargets = new Vector3[LANDMARK_COUNT];
    public GameObject[] instances = new GameObject[LANDMARK_COUNT];
    public LineRenderer[] lines = new LineRenderer[LINES_COUNT];
    // these virtual transforms are not actually provided by mediapipe pose, but are required for avatars.
    // so I just manually compute them
    private Transform virtualNeck;
    private Transform virtualHip;
    public bool active;
    
    public Transform GetLandmark(Landmark mark)
    {
        return instances[(int)mark].transform;
    }
    public Transform GetVirtualNeck()
    {
        return virtualNeck;
    }
    public Transform GetVirtualHip()
    {
        return virtualHip;
    }

    public Body(int id, GameObject parentPrefab, GameObject landmarkPrefab, GameObject linePrefab, float s, GameObject headPrefab)
    {
        if (parentPrefab == null)
        {
            return;
        }
        // GameObject character = UnityEngine.Object.Instantiate(parentPrefab, new Vector3(0f, 0f, -10000f), Quaternion.identity);
        parent = parentPrefab.transform;

        virtualNeck = new GameObject($"VirtualNeck-{id}").transform;
        virtualHip = new GameObject($"VirtualHip-{id}").transform;
        for (int i = 0; i < instances.Length; ++i)
        {
            instances[i] = UnityEngine.Object.Instantiate(landmarkPrefab);// GameObject.CreatePrimitive(PrimitiveType.Sphere);
            instances[i].transform.localScale = Vector3.one * s;
            instances[i].transform.parent = parent;
            instances[i].name = ((Landmark)i).ToString();
        }
        for (int i = 0; i < lines.Length; ++i)
        {
            lines[i] = UnityEngine.Object.Instantiate(linePrefab).GetComponent<LineRenderer>();
            lines[i].transform.parent = parent;
        }

        if (headPrefab)
        {
            GameObject head = UnityEngine.Object.Instantiate(headPrefab);
            head.transform.parent = instances[(int)Landmark.NOSE].transform;
            head.transform.localPosition = headPrefab.transform.position;
            head.transform.localRotation = headPrefab.transform.localRotation;
            head.transform.localScale = headPrefab.transform.localScale;
        }
    }

    public Body(Transform parent, GameObject landmarkPrefab, GameObject linePrefab, float s, GameObject headPrefab)
    {
        this.parent = UnityEngine.Object.Instantiate(characterPrefab).transform;
        virtualNeck = new GameObject("VirtualNeck").transform;
        virtualHip = new GameObject("VirtualHip").transform;
        for (int i = 0; i < instances.Length; ++i)
        {
            instances[i] = UnityEngine.Object.Instantiate(landmarkPrefab);
            instances[i].transform.localScale = Vector3.one * s;
            instances[i].transform.parent = parent;
            instances[i].name = ((Landmark)i).ToString();
        }
        for (int i = 0; i < lines.Length; ++i)
        {
            lines[i] = UnityEngine.Object.Instantiate(linePrefab).GetComponent<LineRenderer>();
            lines[i].transform.parent = parent;
        }

        if (headPrefab)
        {
            GameObject head = UnityEngine.Object.Instantiate(headPrefab);
            head.transform.parent = instances[(int)Landmark.NOSE].transform;
            head.transform.localPosition = headPrefab.transform.position;
            head.transform.localRotation = headPrefab.transform.localRotation;
            head.transform.localScale = headPrefab.transform.localScale;
        }
    }

    public void Update(int pointIdx, Vector3 position)
    {
        for (int i = 0; i < LANDMARK_COUNT; ++i)
        {
            Vector3 p = localPositionTargets[i];
            instances[i].transform.localPosition = Vector3.MoveTowards(instances[i].transform.localPosition, p, Time.deltaTime * 10f);
            positionsBuffer[i] = new Client.AccumulatedBuffer(Vector3.zero, 0);
        }

        virtualNeck.transform.position = (instances[(int)Landmark.RIGHT_SHOULDER].transform.position + instances[(int)Landmark.LEFT_SHOULDER].transform.position) / 2f;
        virtualHip.transform.position = (instances[(int)Landmark.RIGHT_HIP].transform.position + instances[(int)Landmark.LEFT_HIP].transform.position) / 2f;

        UpdateLines();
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

    public void Destroy()
    {
        foreach (var lr in lines) if (lr) UnityEngine.Object.Destroy(lr.gameObject);
        foreach (var go in instances) if (go) UnityEngine.Object.Destroy(go);
        if (virtualNeck) UnityEngine.Object.Destroy(virtualNeck.gameObject);
        if (virtualHip) UnityEngine.Object.Destroy(virtualHip.gameObject);
        if (parent) UnityEngine.Object.Destroy(parent.gameObject);
    }

}