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

    public LockedStream(Stream inner) => _inner = inner;

    internal Stream Inner => _inner;

    public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try { await _inner.WriteAsync(buffer, offset, count, ct).ConfigureAwait(false); }
        finally { _writeLock.Release(); }
    }

    public override async Task FlushAsync(CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try { await _inner.FlushAsync(ct).ConfigureAwait(false); }
        finally { _writeLock.Release(); }
    }

    // Reads delegate straight through (no lock).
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

    public override void Close()
    {
        if (Interlocked.CompareExchange(ref _closed, 1, 0) != 0) return;
        try { _inner.Close(); } catch { /* best effort */ }
        // Intentionally NOT disposing _writeLock: a write may still be unwinding,
        // and disposing it would surface ObjectDisposedException instead of a clean close.
        base.Close();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) Close();
        base.Dispose(disposing);
    }
}
