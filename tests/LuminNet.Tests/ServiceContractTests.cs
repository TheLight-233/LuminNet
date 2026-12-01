using System.Buffers;
using LuminNet.Enum;
using LuminNet.Utility;
using LuminPack.Attribute;
using LuminPack.Utility;
using LuminThread;
using Samples;
using Xunit;

namespace LuminNet.Tests;

public enum Shape : short { First = -7, Second = 91 }

[LuminPackable]
public partial class Snapshot { public int Value; }

public interface IInventory : IRpcService
{
    Task<string> DescribeAsync(Shape kind, bool enabled, string name);
    byte[] Echo(byte[] data);
    Snapshot Update(Snapshot snapshot, int delta);
    int ReadPeer(Session session);
    Task<int> Wait(int value);
    void Notify(int value);
    int Last();
}

public partial class ProtocolTests
{
    private sealed class Inventory : IInventory
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _last;
        public async Task<string> DescribeAsync(Shape kind, bool enabled, string name)
        {
            await Task.Yield();
            return $"{kind}/{enabled}/{name}";
        }
        public byte[] Echo(byte[] data) => data;
        public Snapshot Update(Snapshot snapshot, int delta) => new() { Value = snapshot.Value + delta };
        public int ReadPeer(Session session) => session.RemoteEndPoint.Port;
        public async Task<int> Wait(int value)
        {
            Started.TrySetResult();
            await Release.Task;
            return value;
        }
        public void Notify(int value) => _last = value;
        public int Last() => _last;
    }

    private sealed class World(int offset) : IWorld
    {
        public Position GetPosition(int playerId) => new(playerId + offset, -offset);
        internal Position LastPosition;
        public void Move(int playerId, Position position) => LastPosition = position;
    }

    [Theory]
    [InlineData(NetworkProtocol.Tcp)]
    [InlineData(NetworkProtocol.Kcp)]
    [InlineData(NetworkProtocol.WebSocket)]
    public async Task GeneratedServicesWorkAcrossAssembliesAndGate(NetworkProtocol protocol)
    {
        int port = FreePort(protocol);
        var server = new Inventory();
        var binding = RpcService.Combine(InventoryRpc.Bind(server), WorldRpc.Bind(new World(100)));
        Assert.Throws<ArgumentException>(() => RpcService.Combine(binding, binding));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            LuminNetwork.Listen(protocol, "127.0.0.1", port, binding);
            using var backend = await LuminNetwork.ConnectAsync("contract-backend", protocol, "127.0.0.1", port, deadline.Token);
            using var client = await LuminNetwork.ConnectAsync(protocol, "127.0.0.1", port, deadline.Token);
            var inventory = client.Inventory("contract-backend");
            await inventory.NotifyAsync(73);
            Assert.Equal(73, await inventory.LastAsync(deadline.Token));
            Assert.Equal(107, (await client.World().GetPositionAsync(7, deadline.Token)).X);
            Assert.Equal("First/True/北", await inventory.DescribeAsync(Shape.First, true, "北", deadline.Token));
            Assert.True(await inventory.ReadPeerAsync(deadline.Token) > 0);
            byte[] large = new byte[50000];
            Random.Shared.NextBytes(large);
            Assert.Equal(large, await inventory.EchoAsync(large, deadline.Token));
            Assert.Empty(await inventory.EchoAsync([], deadline.Token));
            await Assert.ThrowsAsync<ArgumentNullException>(async () => await inventory.EchoAsync(null!, deadline.Token));
            await Assert.ThrowsAsync<IOException>(async () => await client.World("contract-missing").GetPositionAsync(7, deadline.Token));
            var result = await inventory.UpdateAsync(new Snapshot { Value = 31 }, 11, deadline.Token);
            Assert.Equal(42, result.Value);

            using var cancel = new CancellationTokenSource();
            var pending = client.Inventory().WaitAsync(88, cancel.Token);
            await server.Started.Task.WaitAsync(deadline.Token);
            cancel.Cancel();
            var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
            Assert.Equal(cancel.Token, canceled.CancellationToken);
            server.Release.TrySetResult();
            Assert.Equal(100, (await client.World().GetPositionAsync(0, deadline.Token)).X);
        }
        finally { server.Release.TrySetResult(); LuminNetwork.Shutdown(); }
    }

    [Fact]
    public async Task EachListenerAndReverseConnectionUseTheirOwnBinding()
    {
        int first = FreePort(NetworkProtocol.Tcp);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var connected = new TaskCompletionSource<Session>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Accepted(Session s)
        {
            if (s.RemoteEndPoint.Port != first) connected.TrySetResult(s);
        }
        LuminNetwork.OnConnected += Accepted;
        try
        {
            LuminNetwork.Listen(NetworkProtocol.Tcp, "127.0.0.1", first, WorldRpc.Bind(new World(10)));
            using var client = await LuminNetwork.ConnectAsync(NetworkProtocol.Tcp, "127.0.0.1", first, deadline.Token, WorldRpc.Bind(new World(20)));
            var peer = await connected.Task.WaitAsync(deadline.Token);
            Assert.Equal(11, (await client.World().GetPositionAsync(1, deadline.Token)).X);
            Assert.Equal(21, (await peer.World().GetPositionAsync(1, deadline.Token)).X);

            int other = FreePort(NetworkProtocol.Tcp);
            LuminNetwork.Listen(NetworkProtocol.Tcp, "127.0.0.1", other, WorldRpc.Bind(new World(30)));
            using var second = await LuminNetwork.ConnectAsync(NetworkProtocol.Tcp, "127.0.0.1", other, deadline.Token);
            Assert.Equal(31, (await second.World().GetPositionAsync(1, deadline.Token)).X);
        }
        finally { LuminNetwork.OnConnected -= Accepted; LuminNetwork.Shutdown(); }
    }

    [Fact]
    public void RpcIndexSurvivesGrowthHolesAndOutOfOrderCompletion()
    {
        var table = new RpcTable();
        var active = new List<RpcCall>();
        var rng = new Random(42);
        for (int i = 0; i < 5000; ++i)
        {
            if (active.Count < 128 && (active.Count == 0 || rng.Next(3) != 0)) active.Add(table.Begin());
            else
            {
                int slot = rng.Next(active.Count);
                var call = active[slot];
                var header = new FrameHeader(FrameKind.Response, 4, call.Id, 0);
                Assert.True(table.Deliver(header, ArrayPool<byte>.Shared.Rent(16)));
                table.End(call, false);
                Assert.False(table.Deliver(header, Array.Empty<byte>()));
                active.RemoveAt(slot);
            }
        }
        foreach (var call in active) table.End(call, false);
        table.Close();
    }

    [Fact]
    public void GeneratedFixedRecordDispatchAllocatesZeroAfterWarmup()
    {
        var world = new World(0);
        var service = WorldRpc.Bind(world);
        using var session = new Session();
        var buffer = new byte[12];
        int code = Protocol.ProtocolHash.Message("service:global::Samples.IWorld.Move(int,global::Samples.Position)->void");
        Send(0);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10000; ++i) Send(i);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
        Assert.Equal(new Position(9999, -9999), world.LastPosition);

        void Send(int i)
        {
            Span<byte> bytes = buffer;
            RpcPayloadWriter.Scalar(ref bytes, 3);
            RpcPayloadWriter.Scalar(ref bytes, (float)i);
            RpcPayloadWriter.Scalar(ref bytes, (float)-i);
            service.Dispatch(session, code, 0, buffer).GetAwaiter().GetResult();
        }
    }

    private readonly struct IntCodec : ILuminNetCodec<int>
    {
        public void Write(LuminBufferWriter output, in int value) => new RpcPayloadWriter(output).Scalar(value);
        public int Read(ReadOnlySpan<byte> input, ref int value)
        {
            value = new RpcPayloadReader(input).Scalar<int>();
            return sizeof(int);
        }
    }

    [Fact]
    public void PooledTypedCompletionsAllocateZeroForSteadyOutOfOrderWindows()
    {
        // Isolate the RPC table, typed completion, pooled payload and result decoder
        // from socket/worker startup. An early reply is legal before the write completes.
        var table = new RpcTable();
        var calls = new RpcCall[32];
        var results = new LuminTask<int>[32];
        var operations = new RpcResult<int, IntCodec>[32];
        int checksum = RunWindow();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) checksum += RunWindow();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, bytes);
        Assert.Equal(1001 * 496, checksum);
        table.Close();

        int RunWindow()
        {
            for (int i = 0; i < calls.Length; i++)
            {
                calls[i] = table.Begin();
                results[i] = RpcResult<int, IntCodec>.Rent(table, calls[i], 7, 0, default, out operations[i]);
            }
            for (int i = calls.Length - 1; i >= 0; i--)
            {
                byte[] frame = ArrayPool<byte>.Shared.Rent(FrameHeader.Size + sizeof(int));
                WireScalar.Write(frame.AsSpan(FrameHeader.Size), i);
                var header = new FrameHeader(FrameKind.Response, 7, calls[i].Id, sizeof(int));
                if (!table.Deliver(header, frame)) throw new InvalidOperationException();
                operations[i].StartWrite(LuminTask.CompletedTask());
            }
            int sum = 0;
            foreach (var result in results) sum += result.GetAwaiter().GetResult();
            return sum;
        }
    }

    [Fact]
    public void FixedWireFieldsUseExactLittleEndianWidthsAndValidateSlices()
    {
        byte[] backing = new byte[16];
        var bytes = backing.AsSpan(1);
        RpcPayloadWriter.Scalar(ref bytes, (short)-2);
        RpcPayloadWriter.Scalar(ref bytes, 0x01020304);
        RpcPayloadWriter.Scalar(ref bytes, -2.5f);
        Assert.Equal(new byte[] { 0xfe, 0xff, 4, 3, 2, 1, 0, 0, 0x20, 0xc0 }, backing[1..11]);
        var reader = new RpcPayloadReader(backing.AsSpan(1, 10));
        Assert.Equal((short)-2, reader.Scalar<short>());
        Assert.Equal(0x01020304, reader.Scalar<int>());
        Assert.Equal(-2.5f, reader.Scalar<float>());
        Assert.Equal(0, reader.Remaining);
        Assert.Throws<InvalidDataException>(() => new RpcPayloadReader(new byte[2]).Scalar<long>());
        Assert.Throws<InvalidDataException>(() => new RpcPayloadReader(new byte[] { 2 }).Boolean());
        Assert.Throws<InvalidDataException>(() => new RpcPayloadReader(new byte[] { 255, 255, 255, 255 }).Bytes());
    }
}
