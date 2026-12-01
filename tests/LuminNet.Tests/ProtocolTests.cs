using System.Net;
using System.Net.Sockets;
using LuminNet.Attribute;
using LuminNet.Enum;
using LuminNet.Generated;
using LuminNet.Utility;
using LuminPack.Attribute;
using Legacy = Samples.Legacy;
using LuminThread;
using Xunit;

[assembly: LuminPackable(typeof(Legacy.Request))]
[assembly: LuminPackable(typeof(Legacy.RequestStruct))]
[assembly: LuminPackable(typeof(Legacy.ResponseStruct))]

namespace LuminNet.Tests;

[LuminPackable, LuminNetMessage, LuminNetRpc(typeof(EchoReply), "backend")]
public partial class Echo
{
    public int Id;
    public byte[] Data = [];
}

[LuminPackable]
public partial class EchoReply
{
    public int Id;
    public byte[] Data = [];
}

[LuminPackable, LuminNetRpc(typeof(ClassEchoReply))]
public partial struct ClassEchoRequest { public int Value; }

[LuminPackable]
public partial class ClassEchoReply { public int Value; }

[LuminProtocol(typeof(ClassEchoRequest), typeof(ClassEchoReply))]
public static partial class ClassEchoService
{
    public static partial LuminTask Handle(Session session, ClassEchoRequest request, ClassEchoReply response)
    {
        response.Value = request.Value + 1;
        return LuminTask.CompletedTask();
    }
}

public static class EchoService
{
    [LuminProtocol(typeof(Legacy.RequestStruct), typeof(Legacy.ResponseStruct))]
    public static void Shared(Session session, Legacy.RequestStruct request, ref Legacy.ResponseStruct response)
        => response.ID = request.ID + 3;

    [LuminProtocol(typeof(Echo), typeof(EchoReply))]
    public static async LuminTask Reply(Session session, Echo request, EchoReply response)
    {
        if (request.Id == -1)
        {
            int op = LuminNetOpCodeHelper.GetRpcOpCodeByShortName<Echo, EchoReply>();
            var nested = await session.SendRpc<Echo, EchoReply>(new Echo { Id = 82 }, op);
            response.Id = nested.Id + 1;
            return;
        }
        if ((request.Id & 1) != 0) await Task.Delay(2);
        response.Id = request.Id;
        response.Data = request.Data;
    }
}

public partial class ProtocolTests
{
    [Fact]
    public async Task GateAppliesAuthorizationBeforeForwardingAndKeepsDirectRpcAvailable()
    {
        LuminNetRuntime.Initialize();
        var oldTimeout = LuminNetwork.RpcTimeout;
        var oldPolicy = LuminNetwork.AuthorizeForwarding;
        LuminNetwork.RpcTimeout = TimeSpan.FromSeconds(8);
        int port = FreePort(NetworkProtocol.Tcp);
        try
        {
            LuminNetwork.AuthorizeForwarding = (_, route) => route == "allowed";
            LuminNetwork.Listen(NetworkProtocol.Tcp, "127.0.0.1", port);
            using var backend = await LuminNetwork.ConnectAsync("backend", NetworkProtocol.Tcp, "127.0.0.1", port);
            using var client = await LuminNetwork.ConnectAsync(NetworkProtocol.Tcp, "127.0.0.1", port);
            await Assert.ThrowsAsync<IOException>(async () => await client.SendEchoForEchoReply(new Echo { Id = 31 }));
            int op = LuminNetOpCodeHelper.GetRpcOpCodeByShortName<Echo, EchoReply>();
            Assert.Equal(31, (await client.SendRpc<Echo, EchoReply>(new Echo { Id = 31 }, op)).Id);
            backend.SetAlias("allowed");
            int responseOp = LuminNetOpCodeHelper.GetRespOpCodeByShortName<EchoReply>();
            Assert.Equal(32, (await client.SendRpc<Echo, EchoReply, ProtocolCodec, ProtocolCodec>(
                new Echo { Id = 32 }, op, responseOp, "allowed")).Id);
        }
        finally
        {
            LuminNetwork.AuthorizeForwarding = oldPolicy;
            LuminNetwork.RpcTimeout = oldTimeout;
            LuminNetwork.Shutdown();
        }
    }

    [Theory]
    [InlineData(NetworkProtocol.Tcp)]
    [InlineData(NetworkProtocol.Kcp)]
    [InlineData(NetworkProtocol.WebSocket)]
    public async Task DirectAndForwardedRpc(NetworkProtocol protocol)
    {
        LuminNetRuntime.Initialize();
        LuminNetwork.RpcTimeout = TimeSpan.FromSeconds(8);
        LuminNetwork.MaxConcurrentHandlers = 32;
        int port = FreePort(protocol);
        try
        {
            LuminNetwork.Listen(protocol, "127.0.0.1", port);
            using var backend = await LuminNetwork.ConnectAsync("backend", protocol, "127.0.0.1", port);
            using var client = await LuminNetwork.ConnectAsync(protocol, "127.0.0.1", port);
            int op = LuminNetOpCodeHelper.GetRpcOpCodeByShortName<Echo, EchoReply>();
            var direct = await client.SendRpc<Echo, EchoReply>(new Echo { Id = 31 }, op);
            Assert.Equal(31, direct.Id);
            Assert.Equal(42, (await client.SendClassEchoRequestForClassEchoReply(new ClassEchoRequest { Value = 41 })).Value);

            // Also cross the per-Send segment limit of the vendored KCP engine.
            var bytes = new byte[protocol == NetworkProtocol.Kcp ? 350_000 : 4096];
            Random.Shared.NextBytes(bytes);
            var destination = new EchoReply { Data = new byte[bytes.Length] };
            var storage = destination.Data;
            var result = await client.SendEchoForEchoReply(new Echo { Id = 7, Data = bytes }, destination);
            Assert.Same(destination, result);
            Assert.Same(storage, result.Data);
            Assert.Equal(bytes, result.Data);

            await Task.WhenAll(Enumerable.Range(0, 24).Select(async i =>
            {
                var reply = await client.SendEchoForEchoReply(new Echo { Id = i });
                Assert.Equal(i, reply.Id);
            }));
            await Assert.ThrowsAsync<IOException>(async () => await client.SendRpc<Echo, EchoReply>(new Echo(), 123));
            LuminNetwork.MaxConcurrentHandlers = 1;
            var nested = await client.SendRpc<Echo, EchoReply>(new Echo { Id = -1 }, op);
            Assert.Equal(83, nested.Id);
            backend.Disconnect();
            await Assert.ThrowsAsync<IOException>(async () => await client.SendEchoForEchoReply(new Echo()));
        }
        finally { LuminNetwork.Shutdown(); LuminNetwork.MaxConcurrentHandlers = 1; }
    }

    [Fact]
    public async Task WriterBackpatchesHeaderAfterGrowthAndReusesDecodedGraph()
    {
        LuminNetRuntime.Initialize();
        var data = new Echo { Id = 17, Data = new byte[140000] };
        Random.Shared.NextBytes(data.Data);
        using var output = new MemoryStream();
        await LuminNetFrameWriter.WriteMessageAsync<Echo, ProtocolCodec>(output, 42, data, "北");
        byte[] frame = output.ToArray();
        var header = FrameHeader.Parse(frame);
        Assert.Equal(FrameKind.ForwardMessage, header.Kind);
        Assert.Equal(42, header.OpCode);
        Assert.Equal(frame.Length - 23, header.Length);
        Assert.Equal(new byte[] { 3, 0, 0, 0, 0xe5, 0x8c, 0x97 }, frame[16..23]);
        var target = new Echo { Data = new byte[data.Data.Length] };
        var instance = target;
        var storage = target.Data;
        LuminNetCodec<Echo>.Read<ProtocolCodec>(frame.AsSpan(23), ref target);
        Assert.Same(instance, target);
        Assert.Same(storage, target.Data);
        Assert.Equal(data.Data, target.Data);
    }

    [Fact]
    public async Task AssemblyPackableBindsSharedModelInEndpoint()
    {
        using var stream = new MemoryStream();
        await LuminNetFrameWriter.WriteMessageAsync<Legacy.RequestStruct, ProtocolCodec>(stream, 7, new Legacy.RequestStruct { ID = 19 });
        var result = new Legacy.RequestStruct();
        LuminNetCodec<Legacy.RequestStruct>.Read<ProtocolCodec>(stream.ToArray().AsSpan(16), ref result);
        Assert.Equal(19, result.ID);

        stream.SetLength(0);
        await LuminNetFrameWriter.WriteMessageAsync<Legacy.Request, ProtocolCodec>(stream, 8, new Legacy.Request { ID = 23 });
        var target = new Legacy.Request();
        var original = target;
        LuminNetCodec<Legacy.Request>.Read<ProtocolCodec>(stream.ToArray().AsSpan(16), ref target);
        Assert.Same(original, target);
        Assert.Equal(23, target.ID);
    }

    [Fact]
    public void NullRecordCannotDispatchPreviousRequest()
    {
        var target = new Echo { Id = 17 };
        Assert.Throws<InvalidDataException>(() => LuminNetCodec<Echo>.Read<ProtocolCodec>(new byte[] { 255 }, ref target));
    }

    [Fact]
    public async Task TimeoutLateResponseAndDisconnectHaveSingleOwner()
    {
        var table = new RpcTable();
        var expired = table.Begin();
        TimeSpan old = LuminNetwork.RpcTimeout;
        LuminNetwork.RpcTimeout = TimeSpan.FromMilliseconds(20);
        try { await Assert.ThrowsAsync<TimeoutException>(async () => await expired.WaitForReplyAsync()); }
        finally { table.End(expired, false); LuminNetwork.RpcTimeout = old; }
        var header = new FrameHeader(FrameKind.Response, 7, expired.Id, 0);
        Assert.False(table.Deliver(header, Array.Empty<byte>()));
        int oldId = expired.Id;
        var disconnected = table.Begin();
        Assert.Same(expired, disconnected);
        Assert.NotEqual(oldId, disconnected.Id);
        Assert.False(table.Deliver(header, Array.Empty<byte>()));
        table.Close();
        await Assert.ThrowsAsync<IOException>(async () => await disconnected.WaitForReplyAsync());
        table.End(disconnected, false);
        Assert.Throws<IOException>(() => table.Begin());
    }

    [Fact]
    public async Task RejectInvalidHeaderAndReadFragmentedFrame()
    {
        var bytes = new byte[FrameHeader.Size];
        new FrameHeader(FrameKind.Request, 7, 4, int.MaxValue).Write(bytes);
        Assert.Throws<InvalidDataException>(() => FrameHeader.Parse(bytes));
        new FrameHeader(FrameKind.Request, 7, 0, 0).Write(bytes);
        Assert.Throws<InvalidDataException>(() => FrameHeader.Parse(bytes));
        new FrameHeader(FrameKind.Request, 7, 4, 1).Write(bytes);
        using var stream = new FragmentedStream(bytes);
        var output = new byte[bytes.Length];
        await LuminNetFrameReader.ReadExactAsync(stream, output, 0, output.Length, default);
        Assert.Equal(bytes, output);
        await Assert.ThrowsAsync<EndOfStreamException>(async () => await LuminNetFrameReader.ReadExactAsync(stream, output, 0, 1, default));
    }

    private sealed class FragmentedStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            => base.ReadAsync(buffer, offset, Math.Min(3, count), ct);
    }

    private static int FreePort(NetworkProtocol protocol)
    {
        using var socket = protocol == NetworkProtocol.Kcp
            ? new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
            : new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }
}
