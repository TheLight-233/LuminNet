using System.Buffers;
using LuminNet.Transport;
using LuminNet.Utility;
using Xunit;

namespace LuminNet.Tests;

public partial class ProtocolTests
{
    [Theory]
    [InlineData(17)]
    [InlineData(22)]
    [InlineData(8192)]
    public async Task GateReadsSplitAndBufferedRoutesWithoutConsumingTheNextPayload(int firstRead)
    {
        using var wire = new MemoryStream();
        using var writer = new BinaryWriter(wire);
        var header = new byte[FrameHeader.Size];
        new FrameHeader(FrameKind.ForwardMessage, 12, 0, 1).Write(header);
        string[] routes = ["北区", "北区", "南区", "Server"];
        for (int i = 0; i < routes.Length; i++)
        {
            byte[] key = System.Text.Encoding.UTF8.GetBytes(routes[i]);
            writer.Write(header);
            writer.Write(key.Length);
            writer.Write(key);
            writer.Write((byte)i);
        }
        using var stream = new Fragmented(wire.ToArray(), firstRead);
        var reader = new BufferedFrameReader(stream);
        string? previous = null;
        var payload = new byte[1];
        for (int i = 0; i < routes.Length; i++)
        {
            Assert.Equal(12, (await reader.ReadHeaderAsync(default)).OpCode);
            string route = await reader.ReadForwardKeyAsync(default);
            Assert.Equal(routes[i], route);
            if (i == 1) Assert.Same(previous, route);
            previous = route;
            await reader.ReadAsync(payload, 0, 1, default);
            Assert.Equal((byte)i, payload[0]);
        }
    }

    [Fact]
    public async Task CoalescedHeadersAndFragmentedLargePayloadStayAligned()
    {
        byte[] first = new byte[FrameHeader.Size + 4];
        new FrameHeader(FrameKind.Message, 8, 0, 4).Write(first);
        first[^1] = 17;
        byte[] second = new byte[FrameHeader.Size + 16000];
        new FrameHeader(FrameKind.Request, 9, 42, 16000).Write(second);
        Random.Shared.NextBytes(second.AsSpan(FrameHeader.Size));
        var wire = first.Concat(second).Concat(first).ToArray();
        using var stream = new Fragmented(wire);
        var reader = new BufferedFrameReader(stream);
        foreach (var expected in new[] { first, second, first })
        {
            var h = await reader.ReadHeaderAsync(default);
            Assert.Equal(FrameHeader.Parse(expected).OpCode, h.OpCode);
            var payload = new byte[h.Length];
            await reader.ReadAsync(payload, 0, h.Length, default);
            Assert.Equal(expected[FrameHeader.Size..], payload);
        }
        await Assert.ThrowsAsync<EndOfStreamException>(async () => await reader.ReadHeaderAsync(default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BatchedSendsCompleteAfterWriteAndPropagateFailure(bool fail)
    {
        using var stream = new ControlledStream();
        var sender = new TcpFrameSender(stream);
        var a = sender.Send(new byte[] { 1 });
        var b = sender.Send(new byte[] { 2 });
        var c = sender.Send(new byte[] { 3 });
        Assert.False(b.IsCompleted);
        if (fail)
        {
            stream.Gate.SetException(new IOException("write failed"));
            await Assert.ThrowsAsync<IOException>(async () => await a);
            await Assert.ThrowsAsync<IOException>(async () => await b);
            await Assert.ThrowsAsync<IOException>(async () => await c);
            await Assert.ThrowsAsync<IOException>(async () => await sender.Send(new byte[] { 4 }));
        }
        else
        {
            stream.Gate.SetResult();
            await a;
            await b;
            await c;
            Assert.Equal(new byte[] { 1, 2, 3 }, stream.ToArray());
            Assert.Equal(2, stream.Writes);
        }
        sender.Close();
    }

    [Fact]
    public async Task LargeBorrowedFramesPreserveOrderAndReleaseWriterAfterSocketWrite()
    {
        using var stream = new ControlledStream();
        var sender = new TcpFrameSender(stream);
        var writer = LuminPack.Utility.LuminBufferWriterPool.Rent();
        try
        {
            byte[] raw = new byte[TcpFrameSender.BatchSize + 1];
            Random.Shared.NextBytes(raw);
            ((IBufferWriter<byte>)writer).GetSpan(raw.Length).Slice(0, raw.Length).Fill(19);
            writer.Advance(raw.Length);
            var first = sender.Send(new byte[] { 1 });
            var second = sender.SendRaw(raw);
            var third = sender.SendLarge(writer);
            var last = sender.Send(new byte[] { 2 });
            Assert.False(third.IsCompleted);
            stream.Gate.SetResult();
            await first;
            await second;
            await third;
            await last;
            Assert.Equal(0, writer.CurrentIndex);
            Assert.Equal(new byte[] { 1 }.Concat(raw).Concat(Enumerable.Repeat((byte)19, raw.Length)).Append((byte)2), stream.ToArray());
        }
        finally { LuminPack.Utility.LuminBufferWriterPool.Return(writer); sender.Close(); }
    }

    [Fact]
    public async Task FullSendQueueRejectsOnlyTheExcessFrame()
    {
        int previous = LuminNetwork.MaxQueuedSendBytes;
        using var stream = new ControlledStream();
        var sender = new TcpFrameSender(stream);
        try
        {
            LuminNetwork.MaxQueuedSendBytes = 2;
            var first = sender.Send(new byte[] { 1 });
            var pending = sender.Send(new byte[] { 2, 3 });
            await Assert.ThrowsAsync<SendQueueFullException>(async () => await sender.Send(new byte[] { 4 }));
            stream.Gate.SetResult();
            await first;
            await pending;
            await sender.Send(new byte[] { 5 });
            Assert.Equal(new byte[] { 1, 2, 3, 5 }, stream.ToArray());
        }
        finally { LuminNetwork.MaxQueuedSendBytes = previous; sender.Close(); }
    }

    [Fact]
    public async Task CancellationCannotSignalRecycledRpcAndEarlyReplySurvivesUntilAwait()
    {
        var table = new RpcTable();
        for (int i = 0; i < 128; i++)
        {
            var canceled = table.Begin();
            using var ct = new CancellationTokenSource();
            var task = canceled.WaitForReplyAsync(ct.Token);
            ct.Cancel();
            try { await task; Assert.Fail("Canceled RPC completed successfully."); }
            catch (OperationCanceledException) { }
            table.End(canceled, false);
            var early = table.Begin();
            var h = new FrameHeader(FrameKind.Response, 1, early.Id, 0);
            Assert.True(table.Deliver(h, ArrayPool<byte>.Shared.Rent(FrameHeader.Size)));
            await early.WaitForReplyAsync();
            early.Reply.Release();
            table.End(early, true);
        }
        table.Close();
    }

    private sealed class Fragmented(byte[] wire, int firstRead = 25) : MemoryStream(wire)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            => base.ReadAsync(buffer[..Math.Min(buffer.Length, Position == 0 ? firstRead : 7)], ct);
    }

    private sealed class ControlledStream : MemoryStream
    {
        internal readonly TaskCompletionSource Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Writes;
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
        {
            Writes++;
            await Gate.Task;
            await base.WriteAsync(bytes, ct);
        }
    }
}
