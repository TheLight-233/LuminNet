using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace LuminNet.Transport;

/// <summary>
/// Serializes WRITES (and write-side flushes) on the wrapped stream so concurrent
/// senders — e.g. an application <c>Send</c> racing the heartbeat ping, or two
/// handlers pushing to the same client — never interleave the bytes of different
/// frames. Reads are delegated directly: a duplex network stream permits one
/// concurrent read together with one concurrent write.
///
/// Every LuminNet frame is emitted in a single <c>WriteAsync</c> call, so per-call
/// serialization is sufficient to keep framing intact on the wire.
/// </summary>
internal sealed class LockedStream : Stream
{
    private readonly Stream _inner;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private int _closed;

    public LockedStream(Stream inner)
    {
        _inner = inner;
        if (inner is System.Net.Sockets.NetworkStream) Frames = new TcpFrameSender(this);
    }

    internal Stream Inner => _inner;

    internal TcpFrameSender? Frames { get; }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

#if NET8_0_OR_GREATER
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder))]
#endif
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try { await _inner.WriteAsync(buffer, ct).ConfigureAwait(false); }
        catch { Dispose(); throw; }
        finally { _writeLock.Release(); }
    }

    public override async Task FlushAsync(CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try { await _inner.FlushAsync(ct).ConfigureAwait(false); }
        finally { _writeLock.Release(); }
    }

    // Reads delegate straight through (no lock).
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        => _inner.ReadAsync(buffer, ct);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        => _inner.ReadAsync(buffer, offset, count, ct);

    public override int Read(byte[] buffer, int offset, int count)
        => _inner.Read(buffer, offset, count);

    public override void Write(byte[] buffer, int offset, int count)
    {
        _writeLock.Wait();
        try { _inner.Write(buffer, offset, count); }
        finally { _writeLock.Release(); }
    }

    public override void Flush()
    {
        _writeLock.Wait();
        try { _inner.Flush(); }
        finally { _writeLock.Release(); }
    }

    public override bool CanRead  => _inner.CanRead;
    public override bool CanWrite => _inner.CanWrite;
    public override bool CanSeek  => false;
    public override long Length   => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value)                => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _closed, 1) == 0)
        {
            Frames?.Close();
            _inner.Dispose();
        }
        base.Dispose(disposing);
    }
}