using System.IO;
using System.Net;
using System.Threading;
using LuminThread;

namespace LuminNet;

public abstract class LuminNetChannel
{
    internal RpcService? Service { get; set; }

    protected internal abstract Stream Stream { get; }

    /// <summary>The peer endpoint, when the transport can supply one (TCP/KCP). Null otherwise.</summary>
    protected internal virtual IPEndPoint? RemoteEndPoint => null;

    public abstract void Connect(string host, int port);

    // Async version used by Session.ConnectAsync; default implementation wraps sync for transports that haven't migrated.
    public virtual LuminTask ConnectAsync(string host, int port, CancellationToken ct = default)
    {
        Connect(host, port);
        return LuminTask.CompletedTask();
    }

    public abstract void Listen(string host, int port);

    public abstract void Disconnect();

    public abstract void StartReceive(Session session);
}
