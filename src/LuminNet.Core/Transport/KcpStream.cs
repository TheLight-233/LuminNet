using System.Net;
using System.Net.Sockets;
using LuminKcp.Core;

namespace LuminNet.Transport;

// Input, updates, writes, reads and disposal all touch the same native segment lists.
internal sealed class KcpStream : Stream
{
    private const int Mtu = 1200;
    private readonly object _gate = new();
    private readonly Socket _socket;
    private readonly EndPoint _peer;
    private readonly SegmentPool _pool = new(128, Mtu);
    private readonly Kcp _engine;
    private readonly Timer _timer;
    private readonly SemaphoreSlim _readable = new(0, 1);
    private const int SendWindowSegments = 512;
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly SemaphoreSlim _sendSpace = new(0, 1);
    private bool _waitingForSpace;
    private readonly byte[] _segment = new byte[Mtu];
#if NETSTANDARD2_1
    private readonly byte[] _datagram = new byte[Mtu];
#endif
    private int _offset, _remaining;
    private bool _closed;

    internal unsafe KcpStream(uint conv, Socket socket, EndPoint peer)
    {
        _socket = socket;
        _peer = peer;
        _engine = Kcp.Create(conv, _pool, &Output, this);
        _engine.SetNoDelay(1, 10, 2, 1);
        _engine.SetWndSize(256, 256);
        _engine.SetMtu(Mtu);
        _engine.SetStreamMode(true);
        _timer = new Timer(static s => ((KcpStream)s!).Update(), this, 10, 10);
    }

    private static unsafe int Output(byte* data, int length, object owner)
    {
        var stream = (KcpStream)owner;
        try
        {
            var packet = new ReadOnlySpan<byte>(data, length);
#if NETSTANDARD2_1
            packet.CopyTo(stream._datagram);
            return stream._socket.SendTo(stream._datagram, 0, length, SocketFlags.None, stream._peer);
#else
            return stream._socket.SendTo(packet, SocketFlags.None, stream._peer);
#endif
        }
        catch (SocketException) { return -1; }
        catch (ObjectDisposedException) { return -1; }
    }

    private void Update()
    {
        lock (_gate)
        {
            if (_closed) return;
            _engine.Update(KcpTime.CurrentMs());
            if (_engine.IsDisconnected) Dispose();
            else if (_engine.WaitSnd < SendWindowSegments && _waitingForSpace)
            {
                _waitingForSpace = false;
                _sendSpace.Release();
            }
        }
    }

    internal void Input(ReadOnlySpan<byte> packet)
    {
        // Both peers use stream mode. Validate segment boundaries before handing bytes to native storage.
        var rest = packet;
        while (rest.Length >= KcpProtocol.IKCP_OVERHEAD)
        {
            uint length = WireScalar.Read<uint>(rest.Slice(20));
            if (rest[5] != 0 || length > Mtu - KcpProtocol.IKCP_OVERHEAD || length > rest.Length - KcpProtocol.IKCP_OVERHEAD) return;
            rest = rest.Slice(KcpProtocol.IKCP_OVERHEAD + (int)length);
        }
        if (!rest.IsEmpty) return;
        lock (_gate)
        {
            if (_closed) return;
            _engine.Input(packet);
            if (_engine.PeekSize() > 0 && _readable.CurrentCount == 0) _readable.Release();
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

#if NET8_0_OR_GREATER
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))]
#endif
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (buffer.IsEmpty) return 0;
        while (true)
        {
            lock (_gate)
            {
                if (_closed) return 0;
                if (_remaining == 0)
                {
                    _offset = 0;
                    int size = _engine.PeekSize();
                    if (size > 0 && size <= buffer.Length)
                        return _engine.Receive(buffer.Span);
                    if (size > 0) _remaining = _engine.Receive(_segment);
                }
                if (_remaining > 0)
                {
                    int n = Math.Min(buffer.Length, _remaining);
                    _segment.AsSpan(_offset, n).CopyTo(buffer.Span);
                    _offset += n;
                    _remaining -= n;
                    return n;
                }
            }
            await _readable.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

#if NET8_0_OR_GREATER
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder))]
#endif
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        await _writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Finish a started frame before admitting another writer. ACKs / retransmits can run
            // while the queue is full, without retaining an unbounded number of native segments.
            while (!buffer.IsEmpty)
            {
                lock (_gate)
                {
                    if (_closed) throw new IOException("KCP stream closed.");
                    if (_engine.WaitSnd < SendWindowSegments)
                    {
                        int n = Math.Min(64 * 1024, buffer.Length);
                        if (_engine.Send(buffer.Span.Slice(0, n)) < 0)
                        {
                            Dispose();
                            throw new IOException("KCP enqueue failed.");
                        }
                        buffer = buffer.Slice(n);
                        continue;
                    }
                    _waitingForSpace = true;
                }
                await _sendSpace.WaitAsync().ConfigureAwait(false);
            }
        }
        finally { _writer.Release(); }
    }

    public override void Write(byte[] buffer, int offset, int count)
        => WriteAsync(buffer, offset, count, default).GetAwaiter().GetResult();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_gate)
            {
                if (_closed) return;
                _closed = true;
                _timer.Dispose();
                if (_waitingForSpace) { _waitingForSpace = false; _sendSpace.Release(); }
                _engine.Dispose();
                _pool.Dispose();
                if (_readable.CurrentCount == 0) _readable.Release();
            }
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => !_closed;
    public override bool CanWrite => !_closed;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long length) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
}