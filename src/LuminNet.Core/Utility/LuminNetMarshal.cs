using System.Runtime.CompilerServices;

namespace LuminNet.Utility;

public static class LuminNetMarshal
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static IntPtr GetMethodTable(object obj)
    {
#if NET8_0_OR_GREATER
        return Unsafe.Add(ref Unsafe.As<byte, IntPtr>(ref Unsafe.As<RawData>(obj).Data), -1);
#else
        return GetMethodTable(obj.GetType());
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static IntPtr GetMethodTable<T>(T obj) where T : class
    {
#if NET8_0_OR_GREATER
        return Unsafe.Add(ref Unsafe.As<byte, IntPtr>(ref Unsafe.As<RawData>(obj).Data), -1);
#else
        return GetMethodTable(obj.GetType());
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static IntPtr GetMethodTable(Type type) => type.TypeHandle.Value;

    private sealed class RawData
    {
        public byte Data = 0;
    }
}
