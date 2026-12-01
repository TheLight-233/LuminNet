using LuminThread;

namespace LuminNet;

// A single receive loop owns the read-ahead window. Payloads handed off to a pending
// RPC or a queued handler have independent lifetimes and never alias this window.
internal sealed class BufferedFrameReader
{
    private readonly Stream _stream;
    private readonly byte[] _window = new byte[8192];
    private int _start, _end;
    private readonly byte[] _keyLength = new byte[sizeof(int)];
    private byte[] _keyBytes = Array.Empty<byte>();
    private byte[] _lastKey = Array.Empty<byte>();
    private string? _lastRoute;

    internal BufferedFrameReader(Stream stream) => _stream = stream;

    internal LuminTask<FrameHeader> ReadHeaderAsync(CancellationToken ct)
        => _end - _start >= FrameHeader.Size
            ? new LuminTask<FrameHeader>(ConsumeHeader())
            : FillHeaderAsync(ct);

    private FrameHeader ConsumeHeader()
    {
        var header = FrameHeader.Parse(_window.AsSpan(_start, FrameHeader.Size));
        _start += FrameHeader.Size;
        return header;
    }

    private async LuminTask<FrameHeader> FillHeaderAsync(CancellationToken ct)
    {
        int remaining = _end - _start;
        if (remaining > 0) _window.AsSpan(_start, remaining).CopyTo(_window);
        _start = 0;
        _end = remaining;
        while (_end < FrameHeader.Size)
        {
            int n = await _stream.ReadAsync(_window.AsMemory(_end), ct).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException();
            _end += n;
        }
        return ConsumeHeader();
    }

    internal int Available => _end - _start;

    // The sole reader advances only after a handler slot is reserved. Dispatch must
    // decode the borrowed bytes synchronously before the next read refills the window.
    internal ReadOnlySpan<byte> Consume(int length)
    {
        var payload = _window.AsSpan(_start, length);
        _start += length;
        return payload;
    }

    internal LuminTask ReadAsync(byte[] target, int offset, int length, CancellationToken ct)
    {
        int available = Math.Min(_end - _start, length);
        _window.AsSpan(_start, available).CopyTo(target.AsSpan(offset, available));
        _start += available;
        return available == length ? LuminTask.CompletedTask()
            : LuminNetFrameReader.ReadExactAsync(_stream, target, offset + available, length - available, ct);
    }

    internal LuminTask<string> ReadForwardKeyAsync(CancellationToken ct)
    {
        if (Available >= sizeof(int))
        {
            int length = WireScalar.Read<int>(_window.AsSpan(_start));
            LuminNetFrameWriter.ValidateKeyLength(length);
            _start += sizeof(int);
            if (Available >= length)
                return new LuminTask<string>(DecodeRoute(Consume(length)));
            return ReadSplitKeyAsync(length, ct);
        }
        return ReadSplitLengthAsync(ct);
    }

    private async LuminTask<string> ReadSplitLengthAsync(CancellationToken ct)
    {
        await ReadAsync(_keyLength, 0, sizeof(int), ct);
        int length = WireScalar.Read<int>(_keyLength);
        LuminNetFrameWriter.ValidateKeyLength(length);
        return await ReadSplitKeyAsync(length, ct);
    }

    private async LuminTask<string> ReadSplitKeyAsync(int length, CancellationToken ct)
    {
        if (_keyBytes.Length < length) _keyBytes = new byte[length];
        await ReadAsync(_keyBytes, 0, length, ct);
        return DecodeRoute(_keyBytes.AsSpan(0, length));
    }

    private string DecodeRoute(ReadOnlySpan<byte> key)
    {
        if (!key.SequenceEqual(_lastKey))
        {
            _lastRoute = LuminNetFrameWriter.RouteEncoding.GetString(key);
            if (_lastKey.Length != key.Length) _lastKey = new byte[key.Length];
            key.CopyTo(_lastKey);
        }
        return _lastRoute!;
    }
}
