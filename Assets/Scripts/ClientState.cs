using System.Net;
using System;
using UnityEngine;

namespace Client
{
    class ClientState
    {
        public int id;
        public Body body;

        public ClientState(int id, Body body)
        {
            this.body = body;
            this.id = id;
        }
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
}
