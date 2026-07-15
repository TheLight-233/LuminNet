using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using LuminPack;
using LuminPack.Utility;
using LuminThread;

namespace LuminNet;

// Wire byte order is LITTLE-ENDIAN for all header fields (opCode/length/rpcId/keyLen),
// guaranteed across architectures via BinaryPrimitives. Payload bytes are produced by
// LuminPack and are its responsibility.
//
// Frame layout:
//   Message:    [4B opCode][4B payloadLen][payload]
//   RPC:        [4B opCode][4B rpcId][4B payloadLen][payload]
//   Forward:    [4B -10][4B keyLen][key][4B innerOp][4B payloadLen][payload]
//   ForwardRpc: [4B -11][4B keyLen][key][4B innerOp][4B clientRpcId][4B payloadLen][payload]

public static class LuminNetFrameWriter
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void GuardPayload(int len)
    {
        if ((uint)len > (uint)LuminNetwork.MaxPayloadLength)
            throw new InvalidDataException(
                $"Outgoing payload length {len} exceeds MaxPayloadLength {LuminNetwork.MaxPayloadLength}.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void GuardKey(int byteLen)
    {
        if ((uint)byteLen == 0 || (uint)byteLen > (uint)LuminNetwork.MaxKeyLength)
            throw new InvalidDataException(
                $"Forward target key byte length {byteLen} is invalid (max {LuminNetwork.MaxKeyLength}).");
    }

    public static async LuminTask WriteMessageAsync<T>(Stream stream, int opCode, T data)
    {
        var w = LuminBufferWriterPool.Rent();
        try
        {
            LuminPackSerializer.Serialize(data, w, LuminNetwork.SerializerOption);
            var payload = w.GetSpan();
            GuardPayload(payload.Length);
            int total = 8 + payload.Length;
            var frame = ArrayPool<byte>.Shared.Rent(total);
            try
            {
                BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0), opCode);
                BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), payload.Length);
                payload.CopyTo(frame.AsSpan(8));
                await stream.WriteAsync(frame, 0, total);
                await stream.FlushAsync();
            }
            finally { ArrayPool<byte>.Shared.Return(frame); }
        }
        finally { LuminBufferWriterPool.Return(w); }
    }

    public static async LuminTask WriteRpcAsync<T>(Stream stream, int opCode, int rpcId, T data)
    {
        var w = LuminBufferWriterPool.Rent();
        try
        {
            LuminPackSerializer.Serialize(data, w, LuminNetwork.SerializerOption);
            var payload = w.GetSpan();
            GuardPayload(payload.Length);
            int total = 12 + payload.Length;
            var frame = ArrayPool<byte>.Shared.Rent(total);
            try
            {
                BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0), opCode);
                BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), rpcId);
                BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(8), payload.Length);
                payload.CopyTo(frame.AsSpan(12));
                await stream.WriteAsync(frame, 0, total);
                await stream.FlushAsync();
            }
            finally { ArrayPool<byte>.Shared.Return(frame); }
        }
        finally { LuminBufferWriterPool.Return(w); }
    }

    public static async LuminTask WriteForwardMessageAsync<T>(
        Stream stream, string targetKey, int innerOpCode, T data)
    {
        var w = LuminBufferWriterPool.Rent();
        try
        {
            LuminPackSerializer.Serialize(data, w, LuminNetwork.SerializerOption);
            var payload    = w.GetSpan();
            GuardPayload(payload.Length);
            int keyByteLen = System.Text.Encoding.UTF8.GetByteCount(targetKey);
            GuardKey(keyByteLen);

            int total = 4 + 4 + keyByteLen + 4 + 4 + payload.Length;
            var frame = ArrayPool<byte>.Shared.Rent(total);
            try
            {
                int off = 0;
                BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(off), LuminNetOpCodes.Forward); off += 4;
                BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(off), keyByteLen);              off += 4;
                // Encode the UTF-8 key straight into the frame buffer — no intermediate allocation.
                System.Text.Encoding.UTF8.GetBytes(targetKey.AsSpan(), frame.AsSpan(off, keyByteLen)); off += keyByteLen;
                BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(off), innerOpCode);              off += 4;
                BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(off), payload.Length);           off += 4;
                payload.CopyTo(frame.AsSpan(off));
                await stream.WriteAsync(frame, 0, total);
                await stream.FlushAsync();
            }
            finally { ArrayPool<byte>.Shared.Return(frame); }
        }
        finally { LuminBufferWriterPool.Return(w); }
    }

    public static async LuminTask WriteForwardRpcMessageAsync<T>(
        Stream stream, string targetKey, int innerOpCode, int clientRpcId, T data)
    {
        var w = LuminBufferWriterPool.Rent();
        try
        {
            LuminPackSerializer.Serialize(data, w, LuminNetwork.SerializerOption);
            var payload    = w.GetSpan();
            GuardPayload(payload.Length);
            int keyByteLen = System.Text.Encoding.UTF8.GetByteCount(targetKey);
            GuardKey(keyByteLen);

            int total = 4 + 4 + keyByteLen + 4 + 4 + 4 + payload.Length;
            var frame = ArrayPool<byte>.Shared.Rent(total);
            try
            {
                int off = 0;
                BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(off), LuminNetOpCodes.ForwardRpc); off += 4;
                BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(off), keyByteLen);                 off += 4;
                System.Text.Encoding.UTF8.GetBytes(targetKey.AsSpan(), frame.AsSpan(off, keyByteLen));   off += keyByteLen;
                BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(off), innerOpCode);                off += 4;
                BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(off), clientRpcId);                off += 4;
                BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(off), payload.Length);             off += 4;
                payload.CopyTo(frame.AsSpan(off));
                await stream.WriteAsync(frame, 0, total);
                await stream.FlushAsync();
            }
            finally { ArrayPool<byte>.Shared.Return(frame); }
        }
        finally { LuminBufferWriterPool.Return(w); }
    }

    /// <summary>
    /// Pipes one message body from src to dst, prefixing it with innerOpCode.
    /// The payload length read from src is validated against MaxPayloadLength.
    /// </summary>
    public static async LuminTask PipeMessageAsync(
        Stream src, Stream dst, int innerOpCode, CancellationToken ct)
    {
        int payloadLen = await LuminNetFrameReader.ReadLengthAsync(src, ct);
        int total      = 8 + payloadLen;
        var frame      = ArrayPool<byte>.Shared.Rent(total);
        try
        {
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0), innerOpCode);
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), payloadLen);
            await LuminNetFrameReader.ReadExactAsync(src, frame, 8, payloadLen, ct);
            await dst.WriteAsync(frame, 0, total);
            await dst.FlushAsync();
        }
        finally { ArrayPool<byte>.Shared.Return(frame); }
    }
}

public static class LuminNetFrameReader
{
    // Raw 32-bit read with NO range check. Use for opCode / rpcId / innerOp,
    // i.e. values that are not buffer sizes. For lengths, use ReadLengthAsync.
    public static async LuminTask<int> ReadInt32Async(Stream stream, CancellationToken ct = default)
    {
        var buf = ArrayPool<byte>.Shared.Rent(4);
        try
        {
            await ReadExactAsync(stream, buf, 0, 4, ct);
            return BinaryPrimitives.ReadInt32LittleEndian(buf);
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }

    /// <summary>Zero-allocation variant reusing a caller-supplied 4-byte buffer.</summary>
    public static async LuminTask<int> ReadInt32Async(Stream stream, byte[] hdr4, CancellationToken ct)
    {
        await ReadExactAsync(stream, hdr4, 0, 4, ct);
        return BinaryPrimitives.ReadInt32LittleEndian(hdr4);
    }

    // Reads a length-prefix and validates 0 < len <= MaxPayloadLength.
    // Throws InvalidDataException on a hostile / corrupt length so a remote peer
    // cannot force a huge (or negative) ArrayPool.Rent. THIS is the single guard
    // that protects every allocation driven by a wire length.
    public static async LuminTask<int> ReadLengthAsync(Stream stream, CancellationToken ct = default)
    {
        var buf = ArrayPool<byte>.Shared.Rent(4);
        try
        {
            await ReadExactAsync(stream, buf, 0, 4, ct);
            int len = BinaryPrimitives.ReadInt32LittleEndian(buf);
            ValidateLength(len);
            return len;
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }

    /// <summary>Zero-allocation length read reusing a caller-supplied 4-byte buffer.</summary>
    public static async LuminTask<int> ReadLengthAsync(Stream stream, byte[] hdr4, CancellationToken ct)
    {
        await ReadExactAsync(stream, hdr4, 0, 4, ct);
        int len = BinaryPrimitives.ReadInt32LittleEndian(hdr4);
        ValidateLength(len);
        return len;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ValidateLength(int len)
    {
        if ((uint)len == 0u || (uint)len > (uint)LuminNetwork.MaxPayloadLength)
            throw new InvalidDataException(
                $"Frame payload length {len} is invalid (allowed 1..{LuminNetwork.MaxPayloadLength}).");
    }

    public static async LuminTask ReadExactAsync(Stream stream, byte[] buffer, int offset, int count, CancellationToken ct)
    {
        int read = 0;
        while (read < count)
        {
            int n = await stream.ReadAsync(buffer, offset + read, count - read, ct);
            if (n == 0) throw new EndOfStreamException();
            read += n;
        }
    }
}
