using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading;

namespace LuminNet;

public static class LuminNetMessagePool<T> where T : new()
{
    // Soft cap so the pool cannot grow unboundedly under sustained load.
    // Instances returned beyond the cap are dropped and collected by the GC.
    private const int MaxPoolSize = 32;

    private static readonly ConcurrentQueue<T> _queue = new();
    private static int _count;

    // The request decoder overwrites the graph. A reply starts with a clean object because
    // the handler may only assign some fields. Reply pooling therefore requires an explicit reset.
    private static readonly bool PoolResponses = !typeof(T).IsValueType && typeof(ILuminNetResettable).IsAssignableFrom(typeof(T));

    public static T RentResponse() => PoolResponses ? Rent() : new T();

    public static void ReturnResponse(T response)
    {
        if (PoolResponses) Return(response);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T Rent()
    {
        if (typeof(T).IsValueType) return new T();
        if (_queue.TryDequeue(out var obj))
        {
            Interlocked.Decrement(ref _count);
            return obj;
        }
        return new T();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Return(T obj)
    {
        if (typeof(T).IsValueType || obj is null) return;

        // Reset state BEFORE re-pooling so stale data never leaks across sessions.
        // (Note: we do NOT Dispose here — a pooled object must remain usable after Return.)
        if (obj is ILuminNetResettable resettable)
            resettable.Reset();

        // Atomic soft cap: reserve a slot first, roll back if we are over the limit.
        if (Interlocked.Increment(ref _count) > MaxPoolSize)
        {
            Interlocked.Decrement(ref _count);
            return;
        }
        _queue.Enqueue(obj);
    }
}
