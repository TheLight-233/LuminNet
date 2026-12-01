using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace LuminNet;

// Only fixed-width protocol scalars cross this boundary. Callers establish the width
// before taking a reference. Unaligned loads also support packets at arbitrary offsets.
internal static class WireScalar
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static T Read<T>(ref byte source) where T : unmanaged
    {
        T value = Unsafe.ReadUnaligned<T>(ref source);
        if (!BitConverter.IsLittleEndian) Reverse(ref value);
        return value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Write<T>(ref byte target, T value) where T : unmanaged
    {
        if (!BitConverter.IsLittleEndian) Reverse(ref value);
        Unsafe.WriteUnaligned(ref target, value);
    }

    private static void Reverse<T>(ref T value) where T : unmanaged
    {
        ref byte first = ref Unsafe.As<T, byte>(ref value);
        for (int i = 0, j = Unsafe.SizeOf<T>() - 1; i < j; i++, j--)
        {
            ref byte left = ref Unsafe.Add(ref first, i);
            ref byte right = ref Unsafe.Add(ref first, j);
            (left, right) = (right, left);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static T Read<T>(ReadOnlySpan<byte> bytes) where T : unmanaged
        => Read<T>(ref MemoryMarshal.GetReference(bytes.Slice(0, Unsafe.SizeOf<T>())));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Write<T>(Span<byte> bytes, T value) where T : unmanaged
        => Write(ref MemoryMarshal.GetReference(bytes.Slice(0, Unsafe.SizeOf<T>())), value);
}
