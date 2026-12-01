using System.Buffers;
using LuminNet.Utility;
using LuminThread;
using LuminPack.Utility;

namespace LuminNet.Transport;

// One socket write in flight per connection. Contending producers append complete
// frames to the next batch. The idle path starts I/O immediately; no batching timer.
internal sealed class TcpFrameSender
{
    internal const int BatchSize = 16 * 1024;
    private readonly Stream _transport;
    private readonly object _gate = new();
    private Batch? _head, _tail, _spare;
    private Receipt? _free;
    private bool _active;
    private volatile Exception? _failure;
    private long _queuedBytes;

    internal TcpWriterPool Writers { get; } = TcpWriterPool.ForConnection();

    internal TcpFrameSender(Stream transport) => _transport = transport;

    internal LuminTask Send(ReadOnlySpan<byte> frame)
    {
        if (frame.Length > BatchSize) throw new ArgumentOutOfRangeException(nameof(frame));
        return Enqueue(frame, default, null);
    }

    internal LuminTask SendRaw(ReadOnlyMemory<byte> frame) => frame.Length <= BatchSize
        ? Send(frame.Span) : Enqueue(default, frame, null);

    internal LuminTask SendLarge(LuminBufferWriter writer) => Enqueue(default, default, writer);

    private LuminTask Enqueue(ReadOnlySpan<byte> frame, ReadOnlyMemory<byte> raw, LuminBufferWriter? writer)
    {
        bool dedicated = writer != null || !raw.IsEmpty;
        int length = writer?.CurrentIndex ?? (dedicated ? raw.Length : frame.Length);
        Receipt receipt;
        Batch? first = null;
        lock (_gate)
        {
            if (_failure != null) throw new IOException("TCP sender closed.", _failure);
            if (_active && _queuedBytes + length > LuminNetwork.MaxQueuedSendBytes)
                throw new SendQueueFullException();
            receipt = _free ?? new Receipt(this);
            _free = receipt.Next;
            receipt.Next = null;
            var batch = _tail;
            if (batch == null || dedicated || batch.Dedicated || length > batch.Buffer.Length - batch.Length)
            {
                batch = _spare ?? new Batch();
                _spare = batch.Next;
                batch.Next = null;
                if (!dedicated && batch.Buffer.Length == 0) batch.Buffer = ArrayPool<byte>.Shared.Rent(BatchSize);
                if (_tail != null) _tail.Next = batch;
                else _head = batch;
                _tail = batch;
            }
            if (dedicated)
            {
                batch.Writer = writer;
                batch.Raw = raw;
            }
            else frame.CopyTo(batch.Buffer.AsSpan(batch.Length));
            batch.Length += length;
            receipt.Next = batch.Receipts;
            batch.Receipts = receipt;
            _queuedBytes += length;
            if (!_active)
            {
                _active = true;
                first = TakeBatch();
            }
        }
        if (first != null) DrainAsync(first).Forget();
        lock (_gate) return receipt.WaitUnderLock();
    }

    internal void Close()
    {
        lock (_gate)
        {
            _failure ??= new IOException("TCP sender closed.");
            _free = null;
            while (_spare != null)
            {
                _spare.ReleaseBuffer();
                _spare = _spare.Next;
            }
        }
    }

    private Batch? TakeBatch()
    {
        var batch = _head;
        if (batch == null) return null;
        _head = batch.Next;
        if (_head == null) _tail = null;
        batch.Next = null;
        _queuedBytes -= batch.Length;
        return batch;
    }

    private async LuminTask DrainAsync(Batch batch)
    {
        while (true)
        {
            if (_failure == null)
            {
                try
                {
                    if (batch.Writer != null)
                        await batch.Writer.WriteToAndResetAsync(_transport, default).ConfigureAwait(false);
                    else
                        await _transport.WriteAsync(batch.Raw.IsEmpty ? batch.Buffer.AsMemory(0, batch.Length) : batch.Raw).ConfigureAwait(false);
                }
                catch (Exception ex) { lock (_gate) _failure = ex; }
            }

            var receipts = batch.Receipts;
            batch.Receipts = null;
            var error = _failure;
            Batch? next;
            lock (_gate)
            {
                next = TakeBatch();
                batch.Length = 0;
                batch.Raw = default;
                batch.Writer = null;
                if (_failure == null)
                {
                    batch.Next = _spare;
                    _spare = batch;
                }
                else batch.ReleaseBuffer();
                if (next == null) _active = false;
            }
            while (receipts != null)
            {
                var following = receipts.Next;
                receipts.Next = null;
                receipts.Finish(error);
                receipts = following;
            }
            if (next == null) return;
            batch = next;
        }
    }

    private sealed class Receipt(TcpFrameSender owner) : NetworkCompletion
    {
        internal Receipt? Next;
        internal void Finish(Exception? error)
        {
            lock (owner._gate) Publish(error);
        }

        protected override void AfterSignal()
        {
            lock (owner._gate)
            {
                ResetCompletion();
                if (owner._failure == null)
                {
                    Next = owner._free;
                    owner._free = this;
                }
            }
        }
    }

    private sealed class Batch
    {
        internal byte[] Buffer = Array.Empty<byte>();
        internal int Length;
        internal Batch? Next;
        internal Receipt? Receipts;

        internal ReadOnlyMemory<byte> Raw;
        internal LuminBufferWriter? Writer;
        internal bool Dedicated => Writer != null || !Raw.IsEmpty;

        internal void ReleaseBuffer()
        {
            if (Buffer.Length != 0) ArrayPool<byte>.Shared.Return(Buffer);
            Buffer = Array.Empty<byte>();
        }
    }
}

internal sealed class SendQueueFullException : IOException
{
    internal SendQueueFullException() : base("Session TCP send queue is full.") { }
}