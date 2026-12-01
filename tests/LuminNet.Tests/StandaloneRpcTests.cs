using LuminNet.Enum;
using RpcHandlers = LuminNet.Generated.RpcHandlers;
using Samples;
using Samples.Protocols;
using System.Collections.Concurrent;
using System.Threading.Channels;
using Xunit;

namespace LuminNet.Tests;

public readonly record struct RepeatRequest(string Text, int Count) : IRpc<string>;
public struct Product : IRpc<ProductReply>
{
    public int Left;
    public int Right;
}
public sealed class ProductReply { public int Value { get; set; } }
public readonly record struct ReadPort : IRpc<int>;
public readonly record struct Notice(int ID) : IMessage;

internal static class StandaloneHandlers
{
    internal static readonly Channel<int> Messages = Channel.CreateUnbounded<int>();
    public static void LogRequest(Request message) => Messages.Writer.TryWrite(message.ID);
    public static async ValueTask Handle(Notice message)
    {
        await Task.Yield();
        Messages.Writer.TryWrite(message.ID);
    }

    public static void Query(Request request, Response response)
        => response.ID = request.ID + 1000;

    public static void Handle(in Add request, ref int reply) => reply = request.A + request.B;

    public static async ValueTask<string> RepeatText(RepeatRequest request)
    {
        await Task.Yield();
        return string.Concat(Enumerable.Repeat(request.Text, request.Count));
    }

    public static void Handle(ref Product request, ProductReply reply)
        => reply.Value = request.Left * request.Right;

    public static int Handle(Session session, ReadPort request) => session.RemoteEndPoint.Port;
}

public partial class ProtocolTests
{
    [Fact]
    public void GeneratedPayloadsAppendToCallerWriterAndRecoverFromPartialWrites()
    {
        using var output = new LuminPack.Utility.LuminBufferWriter(true);
        Assert.Equal(4, RequestRpcProtocol.WriteRequest(output, new Request { ID = 123 }));
        Assert.Equal(4, RequestRpcProtocol.WriteResponse(output, new Response { ID = 456 }));
        Assert.Equal(new byte[] { 123, 0, 0, 0, 200, 1, 0, 0 }, output.GetSpan().ToArray());

        string large = new('北', 50_000);
        int start = output.CurrentIndex;
        int length = RepeatRequestRpcProtocol.WriteRequest(output, new RepeatRequest(large, 2));
        Assert.Equal(150_008, length);
        Assert.Equal(new RepeatRequest(large, 2), RepeatRequestRpcProtocol.ReadRequest(output.GetSpan().Slice(start, length)));
        int end = output.CurrentIndex;
        int limit = LuminNetwork.MaxPayloadLength;
        try
        {
            LuminNetwork.MaxPayloadLength = 5;
            Assert.Throws<InvalidDataException>(() => RepeatRequestRpcProtocol.WriteRequest(output, new RepeatRequest("A", 2)));
            Assert.Equal(end, output.CurrentIndex);
        }
        finally { LuminNetwork.MaxPayloadLength = limit; }
        Assert.Equal(123, RequestRpcProtocol.ReadRequest(output.GetSpan()[..4]).ID);
        Assert.Equal(4, AddRpcProtocol.WriteResponse(output, 7));
        Assert.Equal(new byte[] { 7, 0, 0, 0 }, output.GetSpan()[end..].ToArray());
    }

    [Fact]
    public void GeneratedStandaloneRequestDecoderRejectsTrailingBytesAndAllocatesZero()
    {
        byte[] wire = [3, 0, 0, 0, 5, 0, 0, 0];
        Assert.Equal(new Add(3, 5), AddRpcProtocol.ReadRequest(wire));
        Assert.Throws<InvalidDataException>(() => AddRpcProtocol.ReadRequest([.. wire, 1]));
        int sum = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10000; i++)
        {
            var request = AddRpcProtocol.ReadRequest(wire);
            int result = 0;
            StandaloneHandlers.Handle(in request, ref result);
            sum += result;
        }
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(80000, sum);
        Assert.Equal(0, bytes);
    }

    [Theory]
    [InlineData(NetworkProtocol.Tcp)]
    [InlineData(NetworkProtocol.Kcp)]
    [InlineData(NetworkProtocol.WebSocket)]
    public async Task IndependentStaticHandlersAcceptDirectArguments(NetworkProtocol protocol)
    {
        int port = FreePort(protocol);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var previousPolicy = LuminNetwork.AuthorizeForwarding;
        var forwarded = new ConcurrentQueue<string>();
        try
        {
            LuminNetwork.AuthorizeForwarding = (_, route) => { forwarded.Enqueue(route); return true; };
            LuminNetwork.Listen(protocol, "127.0.0.1", port, RpcHandlers.All);
            using var backend = await LuminNetwork.ConnectAsync("standalone", protocol, "127.0.0.1", port, deadline.Token);
            using var defaultBackend = await LuminNetwork.ConnectAsync("Server", protocol, "127.0.0.1", port, deadline.Token);
            using var client = await LuminNetwork.ConnectAsync(protocol, "127.0.0.1", port, deadline.Token);
            var request = new Request { ID = 7 };
            Assert.Equal(2000, (await client.RequestAsync(1000, deadline.Token)).ID);
            Assert.Equal(1007, (await client.RequestAsync(request, deadline.Token, route: null)).ID);
            Assert.Equal(1007, (await client.SendRpc(request, deadline.Token, route: "standalone")).ID);
            await client.SendRequest(322);
            Assert.Equal(322, await StandaloneHandlers.Messages.Reader.ReadAsync(deadline.Token));
            await client.Send(request, route: "standalone");
            Assert.Equal(7, await StandaloneHandlers.Messages.Reader.ReadAsync(deadline.Token));
            await client.SendRequest(request, route: null);
            Assert.Equal(7, await StandaloneHandlers.Messages.Reader.ReadAsync(deadline.Token));
            await client.Send(new Notice(21));
            Assert.Equal(21, await StandaloneHandlers.Messages.Reader.ReadAsync(deadline.Token));
            Assert.Equal(new[] { "Server", "standalone", "Server", "standalone" }, forwarded.ToArray());
            var add = new Add(1, 2);
            Assert.Equal(3, await client.SendRpc(in add, deadline.Token));
            Assert.Equal(8, await client.AddAsync(3, 5, deadline.Token));
            Assert.Equal(8, await client.AddAsync(9, -1, deadline.Token, route: "standalone"));
            Assert.Equal("北北北", await client.RepeatAsync("北", 3, deadline.Token));
            Assert.Equal(42, (await client.ProductAsync(6, 7, deadline.Token)).Value);
            Assert.True(await client.ReadPortAsync(deadline.Token) > 0);
        }
        finally { LuminNetwork.AuthorizeForwarding = previousPolicy; LuminNetwork.Shutdown(); }
    }
}
