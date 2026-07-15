using System.Runtime.CompilerServices;

namespace LuminNet.Utility;

public static class LuminNetOpCodeHelper
{
    // All control op-codes (Ping/Pong/Heartbeat/Forward/ForwardRpc) are negative
    // (see LuminNetOpCodes). Business op-codes are therefore masked into the
    // non-negative range [0, int.MaxValue] so a user message can NEVER hash onto
    // a reserved control code and be silently mis-routed.
    // This MUST stay byte-for-byte in sync with LuminNetSourceGenerator.ShortHash.
    private const int OpCodeMask = 0x7FFFFFFF;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ShortHash(string name)
    {
        unchecked
        {
            int h = 5381;
            foreach (char c in name)
                h = ((h << 5) + h) ^ c;
            return h & OpCodeMask;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetMessageOpCodeByShortName<T>()
        => ShortHash(typeof(T).Name);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetRpcOpCodeByShortName<TRequest, TResponse>()
        => ShortHash(typeof(TRequest).Name + "\u2192" + typeof(TResponse).Name);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetRespOpCodeByShortName<TResponse>()
        => ShortHash("\u2190" + typeof(TResponse).Name);

    // Retained for callers that need an exact FQN-based hash.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetStableHash(string messageTypeFullName, string? responseTypeFullName = null)
    {
        string combined = responseTypeFullName == null
            ? messageTypeFullName
            : $"{messageTypeFullName}\u2192{responseTypeFullName}";
        unchecked
        {
            int h = 5381;
            foreach (char c in combined)
                h = ((h << 5) + h) ^ c;
            return h & OpCodeMask;
        }
    }
}
