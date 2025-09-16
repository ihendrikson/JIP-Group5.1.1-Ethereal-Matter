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

class ServerClientState
{
    public int id;
    public IPEndPoint ep;
    public double lastSeen;

    public ServerClientState(int id, IPEndPoint ep)
    {
        this.id = id;
        this.ep = ep;
        this.lastSeen = Time.realtimeSinceStartupAsDouble;
    }
}
