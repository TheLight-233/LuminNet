using System.Net;
using System.Net.Sockets;
using LuminNet;
using LuminNet.Attribute;
using LuminNet.Enum;
using LuminNet.Generated;
using LuminNet.Log;
using LuminPack.Attribute;

LuminNetRuntime.Initialize(NullLog.Instance);
LuminNetwork.RpcTimeout = TimeSpan.FromSeconds(10);
foreach (NetworkProtocol protocol in new[] { NetworkProtocol.Tcp, NetworkProtocol.Kcp })
{
    await SmokeAsync(protocol, false).WaitAsync(TimeSpan.FromSeconds(30));
    await SmokeAsync(protocol, true).WaitAsync(TimeSpan.FromSeconds(30));
}
Console.WriteLine($"Package smoke passed on {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}.");

static async Task SmokeAsync(NetworkProtocol protocol, bool useService)
{
    int port;
    using (var reservation = new Socket(AddressFamily.InterNetwork,
        protocol == NetworkProtocol.Tcp ? SocketType.Stream : SocketType.Dgram,
        protocol == NetworkProtocol.Tcp ? ProtocolType.Tcp : ProtocolType.Udp))
    {
        reservation.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        port = ((IPEndPoint)reservation.LocalEndPoint!).Port;
    }
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    try
    {
        LuminNetwork.Listen(protocol, "127.0.0.1", port, useService ? RpcHandlers.All : null);
        using var session = await LuminNetwork.ConnectAsync(protocol, "127.0.0.1", port, deadline.Token);
        if (useService)
        {
            await session.Send(new AddRequest(20, 22));
            int sum = await AddHandler.Messages.Reader.ReadAsync(deadline.Token);
            if (sum != 42) throw new InvalidDataException("The standalone message was decoded incorrectly.");
        }
        int reply = useService ? await session.SendRpc(new AddRequest(40, 2), deadline.Token)
            : (await session.SendPingForPong(new Ping { Value = 41 })).Value;
        if (reply != 42) throw new InvalidDataException($"{protocol} returned an incorrect RPC response.");
    }
    finally { LuminNetwork.Shutdown(); }
}

[LuminPackable, LuminNetRpc(typeof(Pong))]
public partial struct Ping { public int Value; }

[LuminPackable]
public partial struct Pong { public int Value; }

public static class SmokeService
{
    [LuminProtocol(typeof(Ping), typeof(Pong))]
#if VERIFY_DIAGNOSTIC
    public void Reply(Session session, Ping request, ref Pong response) => response.Value = request.Value + 1;
#else
    public static void Reply(Session session, Ping request, ref Pong response) => response.Value = request.Value + 1;
#endif
}

public readonly record struct AddRequest(int Left, int Right) : IMessage, IRpc<int>;

public static class AddHandler
{
    internal static readonly System.Threading.Channels.Channel<int> Messages = System.Threading.Channels.Channel.CreateUnbounded<int>();
    public static void RecordSum(in AddRequest message) => Messages.Writer.TryWrite(message.Left + message.Right);
    public static void Add(in AddRequest request, ref int reply) => reply = request.Left + request.Right;
}
