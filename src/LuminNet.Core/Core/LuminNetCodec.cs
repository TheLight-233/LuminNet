using System.Runtime.CompilerServices;
using LuminPack.Utility;

namespace LuminNet;

/// <summary>Generated in the protocol assembly so LuminPack binds to concrete model overloads.</summary>
public interface ILuminNetCodec<T>
{
    void Write(LuminBufferWriter output, in T value);
    int Read(ReadOnlySpan<byte> input, ref T value);
}

public static class LuminNetCodec<T>
{
    private static ILuminNetCodec<T>? _codec;

    public static void Register<TCodec>() where TCodec : struct, ILuminNetCodec<T>
        => _codec = default(TCodec);

    internal static ILuminNetCodec<T> Registered => _codec ??
        throw new InvalidOperationException($"Initialize the generated protocol containing {typeof(T)} before sending it.");

    /// <summary>Appends one network payload and returns its byte length. The caller owns the buffer.</summary>
    public static int Write<TCodec>(LuminBufferWriter output, in T value)
        where TCodec : struct, ILuminNetCodec<T>
    {
        if (output == null) throw new ArgumentNullException(nameof(output));
        if (value is null) throw new ArgumentNullException(nameof(value));
        int start = output.CurrentIndex;
        try
        {
            default(TCodec).Write(output, in value);
            int length = output.CurrentIndex - start;
            FrameHeader.ValidateLength(length);
            return length;
        }
        catch
        {
            // Keep the already-published prefix and discard partial fields and serializer state.
            output.Reset();
            output.Advance(start);
            throw;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Read<TCodec>(ReadOnlySpan<byte> payload, ref T value)
        where TCodec : struct, ILuminNetCodec<T>
    {
        // LuminPack leaves a supplied object in place for a null object record. Start that
        // record from an empty root so a peer can never dispatch the previous pooled value.
        if (!typeof(T).IsValueType && payload.Length == 1 && payload[0] == byte.MaxValue) value = default!;
        if (default(TCodec).Read(payload, ref value) != payload.Length || value is null)
            throw new InvalidDataException($"Null, incomplete or trailing payload for {typeof(T)}.");
    }
}

internal readonly struct RegisteredCodec<T> : ILuminNetCodec<T>
{
    public void Write(LuminBufferWriter output, in T value) => LuminNetCodec<T>.Registered.Write(output, in value);
    public int Read(ReadOnlySpan<byte> input, ref T value) => LuminNetCodec<T>.Registered.Read(input, ref value);
}
