using System.Buffers;
using System.Runtime.CompilerServices;
using LuminPack.Utility;

namespace LuminNet;

/// <summary>A generated codec for an exact number of wire bytes, independent of CLR struct layout.</summary>
public interface IFixedRpcCodec<T> : ILuminNetCodec<T>
{
    int Size(in T value);
    void WriteFixed(Span<byte> bytes, in T value);
}

internal static class FixedRpcCodec<T, TCodec> where TCodec : struct, ILuminNetCodec<T>
{
    // One cold-path interface box per closed codec pair. Variable-width codecs skip this path.
    internal static readonly IFixedRpcCodec<T>? Instance = default(TCodec) is IFixedRpcCodec<T> codec ? codec : null;
}

/// <summary>Checked little-endian field reader used by generated service codecs.</summary>
public ref struct RpcPayloadReader
{
    private ReadOnlySpan<byte> _remaining;
    public RpcPayloadReader(ReadOnlySpan<byte> input) => _remaining = input;
    public int Remaining => _remaining.Length;

    private ReadOnlySpan<byte> Take(int length)
    {
        if ((uint)length > (uint)_remaining.Length) throw new InvalidDataException("Truncated RPC field.");
        var field = _remaining.Slice(0, length);
        _remaining = _remaining.Slice(length);
        return field;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T Scalar<T>() where T : unmanaged => WireScalar.Read<T>(Take(Unsafe.SizeOf<T>()));

    public bool Boolean() => Scalar<byte>() switch
    {
        0 => false, 1 => true, _ => throw new InvalidDataException("Invalid RPC Boolean.")
    };

    public ReadOnlySpan<byte> Block() => Take(Scalar<int>());
    public string Text() => LuminNetFrameWriter.RouteEncoding.GetString(Block());
    public byte[] Bytes() => Block().ToArray();
}

/// <summary>Appends service fields directly to the frame writer. Block offsets survive writer growth.</summary>
public readonly struct RpcPayloadWriter
{
    private readonly LuminBufferWriter _output;
    public RpcPayloadWriter(LuminBufferWriter output) => _output = output;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Span<byte> Reserve(int size)
    {
        var field = ((IBufferWriter<byte>)_output).GetSpan(size).Slice(0, size);
        _output.Advance(size);
        return field;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Scalar<T>(T value) where T : unmanaged => WireScalar.Write(Reserve(Unsafe.SizeOf<T>()), value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Scalar<T>(ref Span<byte> bytes, T value) where T : unmanaged
    {
        WireScalar.Write(bytes, value);
        bytes = bytes.Slice(Unsafe.SizeOf<T>());
    }

    public static void AppendFixed<T, TCodec>(LuminBufferWriter output, in T value)
        where TCodec : struct, IFixedRpcCodec<T>
    {
        int size = default(TCodec).Size(in value);
        default(TCodec).WriteFixed(((IBufferWriter<byte>)output).GetSpan(size).Slice(0, size), in value);
        output.Advance(size);
    }

    public void Boolean(bool value) => Scalar((byte)(value ? 1 : 0));

    public void Text(string value)
    {
        if (value == null) throw new ArgumentNullException(nameof(value));
        int size = LuminNetFrameWriter.RouteEncoding.GetByteCount(value);
        FrameHeader.ValidateLength(size);
        Scalar(size);
        LuminNetFrameWriter.RouteEncoding.GetBytes(value.AsSpan(), Reserve(size));
    }

    public void Bytes(byte[] value)
    {
        if (value == null) throw new ArgumentNullException(nameof(value));
        FrameHeader.ValidateLength(value.Length);
        Scalar(value.Length);
        value.AsSpan().CopyTo(Reserve(value.Length));
    }

    public int BeginBlock()
    {
        int offset = _output.CurrentIndex;
        Scalar(0);
        return offset;
    }

    public void EndBlock(int offset)
    {
        var prefix = _output.GetSpan().Slice(offset, sizeof(int));
        int length = _output.CurrentIndex - offset - sizeof(int);
        FrameHeader.ValidateLength(length);
        WireScalar.Write(prefix, length);
    }
}
