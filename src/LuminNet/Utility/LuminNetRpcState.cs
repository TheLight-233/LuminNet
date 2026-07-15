using System;
using System.Runtime.CompilerServices;
using System.Threading;
using LuminPack.Utility;
using LuminThread.AsyncEx;

namespace LuminNet.Utility;

/// <summary>
/// Non-generic handle so a Session can fault a pending RPC of any response type
/// (e.g. on disconnect) without knowing T.
/// </summary>
public interface ILuminNetRpcState
{
    /// <summary>Transition the awaiting RPC to faulted (idempotent). Wakes the waiter.</summary>
    bool Fault(string reason);
}

public class LuminNetRpcState<T1> : ILuminNetRpcState, IDisposable
#if NET8_0_OR_GREATER
    , IPooledObjectPolicy<LuminNetRpcState<T1>>
#endif
{
    public AsyncManualResetEvent Source = new();
    public T1 Item1;

    // 0 = pending, 1 = completed/faulted. Guarantees exactly ONE party (a result,
    // a timeout, or a disconnect) ever mutates Item1/Source — eliminating the
    // complete-vs-timeout race around a pooled state.
    private int _completed;

    public bool    Faulted     { get; private set; }
    public string? FaultReason { get; private set; }

    private CancellationTokenSource? _cts;
    internal CancellationToken WaitToken { get; private set; }

    /// <summary>Set the result if still pending. Returns false if already completed/faulted.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TrySetResult(T1 result)
    {
        if (Interlocked.CompareExchange(ref _completed, 1, 0) != 0) return false;
        Item1 = result;
        Source.Set();
        return true;
    }

    /// <summary>Fault the RPC if still pending. Returns false if already completed/faulted.</summary>
    public bool Fault(string reason)
    {
        if (Interlocked.CompareExchange(ref _completed, 1, 0) != 0) return false;
        Faulted     = true;
        FaultReason = reason;
        Source.Set();
        return true;
    }

    internal void ArmTimeout(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero)
        {
            WaitToken = CancellationToken.None;
            return;
        }
#if NET6_0_OR_GREATER
        _cts ??= new CancellationTokenSource();
        if (!_cts.TryReset())
        {
            _cts.Dispose();
            _cts = new CancellationTokenSource();
        }
        _cts.CancelAfter(timeout);
#else
        _cts?.Dispose();
        _cts = new CancellationTokenSource(timeout);
#endif
        WaitToken = _cts.Token;
    }

    internal void DisarmTimeout()
    {
#if NET6_0_OR_GREATER
        _cts?.TryReset();
#else
        _cts?.Dispose();
        _cts = null;
#endif
        WaitToken = CancellationToken.None;
    }

    /// <summary>Reset all transient state before the instance returns to the pool.</summary>
    internal void ResetForPool()
    {
        Item1       = default!;
        Faulted     = false;
        FaultReason = null;
        Volatile.Write(ref _completed, 0);
        Source.Reset();
        DisarmTimeout();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Deconstruct(out T1 item1) => item1 = Item1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Dispose() => LuminNetRpcStatePool<T1>.Return(this);

#if NET8_0_OR_GREATER
    // Implicit implementation of the static-abstract pool policy (same pattern Session used).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminNetRpcState<T1> Create() => new();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Return(LuminNetRpcState<T1> obj) => true;
#endif
}

public static class LuminNetRpcStatePool<T1>
{
#if NET8_0_OR_GREATER
    private static readonly ObjectPool<LuminNetRpcState<T1>> _pool = new();
#else
    private static readonly ObjectPool<LuminNetRpcState<T1>> _pool = new(new RpcStatePoolPolicy());
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminNetRpcState<T1> Create()
    {
        var obj = _pool.Rent();
        obj.ArmTimeout(LuminNetwork.RpcTimeout);
        return obj;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static LuminNetRpcState<T1> Create(in T1 item1)
    {
        var obj = Create();
        obj.Item1 = item1;
        return obj;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Return(LuminNetRpcState<T1> tuple)
    {
        tuple.ResetForPool();
        _pool.Return(tuple);
    }

#if !NET8_0_OR_GREATER
    private sealed class RpcStatePoolPolicy : IPooledObjectPolicy<LuminNetRpcState<T1>>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public LuminNetRpcState<T1> Create() => new();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Return(LuminNetRpcState<T1> obj) => true;
    }
#endif
}
