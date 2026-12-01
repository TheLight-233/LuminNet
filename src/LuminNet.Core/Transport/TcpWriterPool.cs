using LuminPack.Utility;

namespace LuminNet.Transport;

// Socket completions move between threads. Pin each connection to a shared writer pool
// so a new I/O worker can reuse its predecessor's buffer. No per-connection 64 KiB lease.
internal sealed class TcpWriterPool
{
    private static readonly TcpWriterPool[] Pools = CreatePools();
    private static int _next;
    private readonly Stack<LuminBufferWriter> _idle = new();

    private static TcpWriterPool[] CreatePools()
    {
        var pools = new TcpWriterPool[Math.Min(Environment.ProcessorCount, 32)];
        for (int i = 0; i < pools.Length; i++) pools[i] = new TcpWriterPool();
        return pools;
    }

    internal static TcpWriterPool ForConnection()
        => Pools[(uint)Interlocked.Increment(ref _next) % (uint)Pools.Length];

    internal LuminBufferWriter Rent()
    {
        lock (_idle)
        {
            if (_idle.Count != 0) return _idle.Pop();
        }
        return new LuminBufferWriter(true);
    }

    internal void Return(LuminBufferWriter writer)
    {
        if (writer.TotalLength > 128 * 1024) writer.ResetAndRelease();
        else writer.Reset();

        lock (_idle)
        {
            if (_idle.Count < 16)
            {
                _idle.Push(writer);
                return;
            }
        }
        writer.Dispose();
    }
}