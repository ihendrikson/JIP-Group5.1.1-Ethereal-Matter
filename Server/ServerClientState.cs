using System.Net;
using System;

namespace ServerClientState
{
    public class ServerClientState
    {
        public int id;
        public IPEndPoint ep;
        public DateTime lastSeen;

        public ServerClientState(int id, IPEndPoint ep)
        {
            this.id = id;
            this.ep = ep;
            this.lastSeen = DateTime.UtcNow;
        }
        
        public void Touch() => lastSeen = DateTime.UtcNow;
    }
}
