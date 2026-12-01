using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using System.Text;
using LuminPack.Utility;
using LuminThread;

namespace LuminNet;

internal enum FrameKind : byte { Message = 1, Request, Response, ForwardMessage, ForwardRequest, Ping, Pong, Error }

internal readonly struct FrameHeader
{
    internal const int Size = 16;
    internal readonly FrameKind Kind;
    internal readonly int OpCode, RpcId, Length;

    internal FrameHeader(FrameKind kind, int opCode, int rpcId, int length)
        => (Kind, OpCode, RpcId, Length) = (kind, opCode, rpcId, length);

    internal void Write(Span<byte> header)
    {
        ref byte first = ref MemoryMarshal.GetReference(header.Slice(0, Size));
        WireScalar.Write(ref first, 0x00024e4cu | ((uint)Kind << 24));
        WireScalar.Write(ref Unsafe.Add(ref first, 4), OpCode);
        WireScalar.Write(ref Unsafe.Add(ref first, 8), RpcId);
        WireScalar.Write(ref Unsafe.Add(ref first, 12), Length);
    }

    internal static FrameHeader Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < Size)
            throw new InvalidDataException("Incomplete LuminNet frame header.");
        ref byte first = ref MemoryMarshal.GetReference(bytes);
        uint tag = WireScalar.Read<uint>(ref first);
        if ((tag & 0xffffffu) != 0x024e4cu)
            throw new InvalidDataException("Expected a LuminNet v2 frame.");
        var kind = (FrameKind)(tag >> 24);
        int op = WireScalar.Read<int>(ref Unsafe.Add(ref first, 4));
        int id = WireScalar.Read<int>(ref Unsafe.Add(ref first, 8));
        int len = WireScalar.Read<int>(ref Unsafe.Add(ref first, 12));
        ValidateLength(len);
        bool valid = kind switch
        {
            FrameKind.Ping or FrameKind.Pong => op == 0 && id == 0 && len == 0,
            FrameKind.Message or FrameKind.ForwardMessage => op >= 0 && id == 0,
            FrameKind.Request or FrameKind.Response or FrameKind.ForwardRequest => op >= 0 && id != 0,
            FrameKind.Error => op >= 0 && id != 0 && len == 0,
            _ => false
        };
        if (!valid) throw new InvalidDataException("Invalid LuminNet frame header.");
        return new FrameHeader(kind, op, id, len);
    }

    internal static void ValidateLength(int length)
    {
        if (length < 0 || length > LuminNetwork.MaxPayloadLength || length > int.MaxValue - Size)
            throw new InvalidDataException($"Invalid LuminNet payload length {length}.");
    }
}

public static class LuminNetFrameWriter
{
    internal static readonly UTF8Encoding RouteEncoding = new(false, true);

    public static LuminTask WriteMessageAsync<T>(Stream stream, int opCode, T data)
        => WriteMessageAsync<T, RegisteredCodec<T>>(stream, opCode, data);

    public static LuminTask WriteMessageAsync<T, TCodec>(Stream stream, int opCode, T data, string? targetKey = null)
        where TCodec : struct, ILuminNetCodec<T>
        => WriteAsync<T, TCodec>(stream, targetKey == null ? FrameKind.Message : FrameKind.ForwardMessage, opCode, 0, targetKey, data);

    // Public low-level RPC writes initiate a request. Replies have their own frame kind in v2.
    public static LuminTask WriteRpcAsync<T>(Stream stream, int opCode, int rpcId, T data)
        => WriteAsync<T, RegisteredCodec<T>>(stream, FrameKind.Request, opCode, rpcId, null, data);

    public static LuminTask WriteResponseAsync<T, TCodec>(Stream stream, int opCode, int rpcId, T data)
        where TCodec : struct, ILuminNetCodec<T>
        => WriteAsync<T, TCodec>(stream, FrameKind.Response, opCode, rpcId, null, data);

    public static LuminTask WriteForwardMessageAsync<T>(Stream stream, string targetKey, int opCode, T data)
        => WriteMessageAsync<T, RegisteredCodec<T>>(stream, opCode, data, targetKey);

    public static LuminTask WriteForwardRpcMessageAsync<T>(Stream stream, string targetKey, int opCode, int rpcId, T data)
        => WriteAsync<T, RegisteredCodec<T>>(stream, FrameKind.ForwardRequest, opCode, rpcId, targetKey, data);

    internal static LuminTask WriteAsync<T, TCodec>(Stream stream, FrameKind kind, int opCode, int rpcId, string? key, in T data)
        where TCodec : struct, ILuminNetCodec<T>
    {
        if (opCode < 0) throw new ArgumentOutOfRangeException(nameof(opCode));
        if (kind is FrameKind.Request or FrameKind.ForwardRequest or FrameKind.Response && rpcId == 0)
            throw new ArgumentOutOfRangeException(nameof(rpcId));
        if (data is null) throw new ArgumentNullException(nameof(data));
        var sender = (stream as Transport.LockedStream)?.Frames;
        if (key == null && sender != null && FixedRpcCodec<T, TCodec>.Instance is { } fixedCodec)
        {
            int size = fixedCodec.Size(in data);
            if ((uint)size <= 256)
            {
                FrameHeader.ValidateLength(size);
                Span<byte> frame = stackalloc byte[FrameHeader.Size + size];
                new FrameHeader(kind, opCode, rpcId, size).Write(frame);
                fixedCodec.WriteFixed(frame.Slice(FrameHeader.Size), in data);
                return sender.Send(frame);
            }
        }
        var writers = sender?.Writers;
        var output = writers?.Rent() ?? LuminBufferWriterPool.Rent();
        try
        {
            int prefix = FrameHeader.Size;
            if (key != null)
            {
                int n = RouteEncoding.GetByteCount(key);
                ValidateKeyLength(n);
                prefix = checked(prefix + 4 + n);
                var header = ((IBufferWriter<byte>)output).GetSpan(prefix);
                WireScalar.Write(header.Slice(FrameHeader.Size), n);
                RouteEncoding.GetBytes(key.AsSpan(), header.Slice(FrameHeader.Size + 4, n));
            }
            else ((IBufferWriter<byte>)output).GetSpan(prefix);
            output.Advance(prefix);
            default(TCodec).Write(output, in data);
            int length = output.CurrentIndex - prefix;
            FrameHeader.ValidateLength(length);
            // Serialize may grow the array. Reacquire the span before backpatching the header.
            new FrameHeader(kind, opCode, rpcId, length).Write(output.GetSpan());
            if (sender != null)
            {
                if (output.CurrentIndex > Transport.TcpFrameSender.BatchSize)
                    return WriteLargeTcpFrameAsync(sender, output);
                var sent = sender.Send(output.GetSpan());
                sender.Writers.Return(output);
                return sent;
            }
        }
        catch
        {
            if (writers == null) LuminBufferWriterPool.Return(output);
            else writers.Return(output);
            throw;
        }
        return WriteStreamAsync(stream, output);
    }

    // A dedicated queued batch borrows this writer until the socket finishes.
    private static async LuminTask WriteLargeTcpFrameAsync(Transport.TcpFrameSender sender, LuminBufferWriter output)
    {
        try { await sender.SendLarge(output); }
        finally { sender.Writers.Return(output); }
    }

    private static async LuminTask WriteStreamAsync(Stream stream, LuminBufferWriter output)
    {
        try
        {
            await output.WriteToAndResetAsync(stream, default);
            await stream.FlushAsync();
        }
        finally { LuminBufferWriterPool.Return(output); }
    }

    internal static void ValidateKeyLength(int length)
    {
        if (length <= 0 || length > LuminNetwork.MaxKeyLength)
            throw new InvalidDataException($"Invalid forwarding key length {length}.");
    }

    internal static async LuminTask WriteRawAsync(Stream stream, FrameHeader header, byte[] frame, CancellationToken ct = default)
    {
        header.Write(frame);
        ct.ThrowIfCancellationRequested();
        if (stream is Transport.LockedStream { Frames: { } sender })
            await sender.SendRaw(frame.AsMemory(0, FrameHeader.Size + header.Length));
        else
        {
            await stream.WriteAsync(frame.AsMemory(0, FrameHeader.Size + header.Length), ct);
            await stream.FlushAsync(ct);
        }
    }
}

public static class LuminNetFrameReader
{
    public static async LuminTask ReadExactAsync(Stream stream, byte[] buffer, int offset, int count, CancellationToken ct)
    {
        while (count > 0)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset, count), ct);
            if (n == 0) throw new EndOfStreamException();
            offset += n;
            count -= n;
        }
    }
}
