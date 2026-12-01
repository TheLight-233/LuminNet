using LuminThread;

namespace LuminNet.Utility;

internal interface IRpcResultCache
{
    void ReturnToPool();
}

// A burst of starts on one producer can resume on many different I/O workers.
// Keep the two continuations with the operation and recycle across those threads.
internal sealed class RpcResult<T, TCodec> : IRpcResultCache where TCodec : struct, ILuminNetCodec<T>
{
    private sealed class Pool { internal RpcResult<T, TCodec>? Head; }
    private static readonly Pool[] Pools = CreatePools();
    private static Pool[] CreatePools()
    {
        var pools = new Pool[Math.Min(32, Environment.ProcessorCount)];
        for (int i = 0; i < pools.Length; ++i) pools[i] = new Pool();
        return pools;
    }

    private readonly Pool _pool;
    private readonly Action _written;
    private readonly Action<Exception?> _replied;
    private RpcResult<T, TCodec>? _next;
    private RpcTable _table = null!;
    private RpcCall _call = null!;
    // Written consumes this receipt exactly once, then subscribes directly to the RPC slot.
#pragma warning disable LUM1007
    private LuminTask _pending;
#pragma warning restore LUM1007
    private ulong _handle;
    private T _reuse = default!;
    private int _responseCode;
    private CancellationToken _token;

    private RpcResult(Pool pool)
    {
        _pool = pool;
        _written = Written;
        _replied = Replied;
    }

    internal static LuminTask<T> Rent(RpcTable table, RpcCall call, int responseCode,
        T reuse, CancellationToken token, out RpcResult<T, TCodec> operation)
    {
        // The caller exclusively owns this live RPC slot. Its usual result type never
        // touches a shared pool. Heterogeneous calls exchange the cached type on a miss.
        if (call.ResultCache is RpcResult<T, TCodec> cached) operation = cached;
        else
        {
            call.ResultCache?.ReturnToPool();
            call.ResultCache = null;
            Pool pool = Pools[table.PoolIndex % (uint)Pools.Length];
            lock (pool)
            {
                operation = pool.Head ?? new RpcResult<T, TCodec>(pool);
                pool.Head = operation._next;
                operation._next = null;
            }
            call.ResultCache = operation;
        }
        var result = LuminTaskSource.Create<T>(out operation._handle);
        operation._table = table;
        operation._call = call;
        operation._reuse = reuse;
        operation._responseCode = responseCode;
        operation._token = token;
        return result;
    }

    internal void StartWrite(LuminTask write)
    {
        _pending = write;
        if (write.IsCompleted) Written();
        else write.UnsafeOnCompleted(_written);
    }

    internal void WriteFailed(Exception error) => Finish(default!, error, false);

    private void Written()
    {
        Exception? replyError;
        try
        {
            _pending.GetResult();
            if (_call.Subscribe(_replied, _token, out replyError)) return;
        }
        catch (Exception error)
        {
            Finish(default!, error, false);
            return;
        }
        Replied(replyError);
    }

    private void Replied(Exception? error)
    {
        if (error != null)
        {
            Finish(default!, error, false);
            return;
        }
        T value;
        try { value = Session.Decode<T, TCodec>(_call.Reply, _responseCode, _reuse); }
        catch (Exception failure)
        {
            Finish(default!, failure, true);
            return;
        }
        Finish(value, null, true);
    }

    private void Finish(T value, Exception? error, bool received)
    {
        ulong handle = _handle;
        var table = _table;
        var call = _call;
        _table = null!;
        _call = null!;
        _pending = default;
        _reuse = default!;
        _token = default;
        table.End(call, received);
        // Publishing can immediately resume user code and rent this instance again.
        if (error == null) LuminTaskSource.SetResult(handle, value);
        else LuminTaskSource.SetException(handle, error);
    }

    void IRpcResultCache.ReturnToPool()
    {
        lock (_pool)
        {
            _next = _pool.Head;
            _pool.Head = this;
        }
    }
}
