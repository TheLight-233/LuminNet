using System.Buffers;
using LuminNet;
using System.Text;
using LuminNet.Generated;
using LuminThread;
using Xunit;

namespace LuminNet.Tests;

public partial class ProtocolTests
{
    [Fact]
    public void FrameLengthLimitAcceptsBoundaryAndRejectsOverrun()
    {
        int previous = LuminNetwork.MaxPayloadLength;
        LuminNetwork.MaxPayloadLength = 256;
        try
        {
            var bytes = new byte[FrameHeader.Size];
            new FrameHeader(FrameKind.Message, 0x11223344, 0, 256).Write(bytes);
            Assert.Equal(new byte[] { 76, 78, 2, 1, 0x44, 0x33, 0x22, 0x11, 0, 0, 0, 0, 0, 1, 0, 0 }, bytes);
            Assert.Equal(256, FrameHeader.Parse(bytes).Length);
            Assert.Throws<InvalidDataException>(() => FrameHeader.Parse(bytes.AsSpan(0, 15)));
            WireScalar.Write(bytes.AsSpan(12), 257);
            Assert.Throws<InvalidDataException>(() => FrameHeader.Parse(bytes));
        }
        finally { LuminNetwork.MaxPayloadLength = previous; }
    }

    [Fact]
    public async Task ForwardKeyUsesStrictUtf8AndByteLimit()
    {
        int previous = LuminNetwork.MaxKeyLength;
        LuminNetwork.MaxKeyLength = 3;
        try
        {
            using var valid = new MemoryStream([3, 0, 0, 0, 0xe5, 0x8c, 0x97]);
            Assert.Equal("北", await new BufferedFrameReader(valid).ReadForwardKeyAsync(default));
            using var invalid = new MemoryStream([1, 0, 0, 0, 0xff]);
            await Assert.ThrowsAsync<DecoderFallbackException>(async () =>
                await new BufferedFrameReader(invalid).ReadForwardKeyAsync(default));
            using var oversized = new MemoryStream([4, 0, 0, 0]);
            await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await new BufferedFrameReader(oversized).ReadForwardKeyAsync(default));
        }
        finally { LuminNetwork.MaxKeyLength = previous; }
    }

    [Fact]
    public async Task WaitingHandlerBudgetTracksRentedCapacityAndRecoversAfterDequeue()
    {
        LuminNetRuntime.Initialize();
        var originalDispatch = LuminNetwork.SessionDispatch!;
        int priorConcurrency = LuminNetwork.MaxConcurrentHandlers;
        int priorCount = LuminNetwork.MaxQueuedHandlers;
        int priorBytes = LuminNetwork.MaxQueuedHandlerBytes;
        var queue = new HandlerQueue();
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = new Session();
        var pool = ArrayPool<byte>.Shared;
        var waiting = pool.Rent(32);
        try
        {
            LuminNetwork.MaxConcurrentHandlers = 1;
            LuminNetwork.MaxQueuedHandlers = 8;
            LuminNetwork.MaxQueuedHandlerBytes = waiting.Length;
            LuminNetwork.RegisterDispatch((_, op, _, _) => op switch
            {
                1 => Wait(releaseFirst.Task),
                2 => Wait(releaseSecond.Task, secondStarted),
                _ => Wait(Task.CompletedTask, thirdStarted)
            });

            Assert.True(Queue(1, pool.Rent(16)));
            Assert.True(Queue(2, waiting));
            Assert.False(Queue(3, pool.Rent(16)));
            releaseFirst.TrySetResult();
            await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(Queue(3, pool.Rent(16)));
            releaseSecond.TrySetResult();
            await thirdStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            queue.Close();
            releaseFirst.TrySetResult();
            releaseSecond.TrySetResult();
            LuminNetwork.RegisterDispatch(originalDispatch);
            LuminNetwork.MaxConcurrentHandlers = priorConcurrency;
            LuminNetwork.MaxQueuedHandlers = priorCount;
            LuminNetwork.MaxQueuedHandlerBytes = priorBytes;
        }

        bool Queue(int opcode, byte[] bytes)
        {
            if (queue.TryDispatch(session, new FrameHeader(FrameKind.Message, opcode, 0, 0), bytes)) return true;
            pool.Return(bytes);
            return false;
        }

        static async LuminTask Wait(Task task, TaskCompletionSource? started = null)
        {
            started?.TrySetResult();
            await task;
        }
    }
}
