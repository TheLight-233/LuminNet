using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LuminThread;

namespace LuminNet.Utility;

// Deliver transfers the rented frame to one waiter. End releases an accepted reply if its write failed.
internal readonly struct RpcReply
{
    internal readonly FrameHeader Header;
    internal readonly byte[] Buffer;
    internal RpcReply(FrameHeader header, byte[] buffer) => (Header, Buffer) = (header, buffer);
    internal void Release() => ArrayPool<byte>.Shared.Return(Buffer);
}

// A single waiter owns this pooled slot until End. The slot is also its own
// thread-pool work item, so completing an RPC never runs application code under
// the table lock or blocks the network reader on a continuation.
internal sealed class RpcCall : NetworkCompletion
{
    private readonly RpcTable _owner;
    internal CancellationTokenRegistration Cancellation;
    private CancellationToken _token;
    internal RpcCall? NextFree;
    internal IRpcResultCache? ResultCache;
    internal long Deadline;
    internal RpcReply Reply;
    internal int Id { get; set; }

    internal RpcCall(RpcTable owner) => _owner = owner;

    internal LuminTask WaitForReplyAsync(CancellationToken ct = default)
    {
        PrepareWait(ct);
        return _owner.Wait(this);
    }

    internal bool Subscribe(Action<Exception?> callback, CancellationToken ct, out Exception? error)
    {
        PrepareWait(ct);
        return _owner.Subscribe(this, callback, out error);
    }

    private void PrepareWait(CancellationToken ct)
    {
        if (!IsCompleted)
        {
            var timeout = LuminNetwork.RpcTimeout;
            if (timeout > TimeSpan.Zero) _owner.Arm(this, timeout);
            if (ct.CanBeCanceled)
            {
                _token = ct;
                Cancellation = ct.Register(static state =>
                {
                    var call = (RpcCall)state!;
                    call._owner.Fail(call, new OperationCanceledException(call._token));
                }, this);
            }
        }
    }

    // Producers and recycling are serialized by the table.
    internal bool TryComplete(RpcReply reply, Exception? error)
    {
        if (IsCompleted) return false;
        Deadline = 0;
        Reply = reply;
        Publish(error);
        return true;
    }

    internal void Reset(bool received)
    {
        if (!received && Reply.Buffer != null) Reply.Release();
        Reply = default;
        ResetCompletion();
        Cancellation = default;
        _token = default;
        Deadline = 0;
    }
}

internal sealed class RpcTable
{
    private static int _nextPool;
    internal readonly uint PoolIndex = unchecked((uint)Interlocked.Increment(ref _nextPool));
    private readonly object _gate = new();
    private RpcCall?[] _slots = Array.Empty<RpcCall?>();
    private RpcCall? _free;
    private int _count;
    private int _seed;
    private bool _closed;
    private Timer? _timer;
    private long _nextWake;
    private static long Milliseconds => (long)(Stopwatch.GetTimestamp() * (1000.0 / Stopwatch.Frequency));

    internal RpcCall Begin()
    {
        lock (_gate)
        {
            if (_closed) throw new IOException("Session disconnected.");
            if (_count >= LuminNetwork.MaxPendingRpcs) throw new IOException("Session RPC capacity reached.");
            if (_count >= _slots.Length - (_slots.Length >> 2)) Grow();
            int id, index;
            do
            {
                id = unchecked(++_seed);
                index = Find(id);
            } while (id == 0 || _slots[index] != null);
            var call = _free ?? new RpcCall(this);
            _free = call.NextFree;
            call.NextFree = null;
            call.Id = id;
            _slots[index] = call;
            _count++;
            return call;
        }
    }

    // Linear probing suits sequential wire IDs. Full IDs remain in the slots so a late
    // reply cannot match a recycled call. The lock covers every probe and resize.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Find(int id)
    {
        int mask = _slots.Length - 1;
        int index = id & mask;
        ref var first = ref MemoryMarshal.GetReference(_slots.AsSpan());
        while (Unsafe.Add(ref first, index) is { } call && call.Id != id)
            index = (index + 1) & mask;
        return index;
    }

    private void Grow()
    {
        var old = _slots;
        _slots = new RpcCall?[old.Length == 0 ? 8 : checked(old.Length * 2)];
        foreach (var call in old)
            if (call != null) _slots[Find(call.Id)] = call;
    }

    private void Remove(int id)
    {
        int mask = _slots.Length - 1;
        int hole = Find(id);
        for (int i = (hole + 1) & mask; _slots[i] is { } next; i = (i + 1) & mask)
        {
            int home = next.Id & mask;
            if (((hole - home) & mask) >= ((i - home) & mask)) continue;
            _slots[hole] = next;
            hole = i;
        }
        _slots[hole] = null;
        --_count;
    }

    internal LuminTask Wait(RpcCall call)
    {
        lock (_gate) return call.WaitUnderLock();
    }

    internal bool Subscribe(RpcCall call, Action<Exception?> callback, out Exception? error)
    {
        lock (_gate) return call.SubscribeUnderLock(callback, out error);
    }

    internal void Arm(RpcCall call, TimeSpan timeout)
    {
        lock (_gate)
        {
            if (call.IsCompleted) return;
            long now = Milliseconds;
            call.Deadline = now + (long)Math.Ceiling(timeout.TotalMilliseconds);
            if (_nextWake == 0 || call.Deadline < _nextWake) WakeAt(now, call.Deadline);
        }
    }

    private void WakeAt(long now, long deadline)
    {
        _nextWake = deadline;
        _timer ??= new Timer(static state => ((RpcTable)state!).Expire(), this, Timeout.Infinite, Timeout.Infinite);
        _timer.Change((int)Math.Min(int.MaxValue, Math.Max(1, deadline - now)), Timeout.Infinite);
    }

    private void Expire()
    {
        lock (_gate)
        {
            if (_closed) return;
            long now = Milliseconds, earliest = long.MaxValue;
            foreach (var call in _slots)
            {
                if (call == null || call.Deadline == 0) continue;
                if (call.Deadline <= now) call.TryComplete(default, new TimeoutException("RPC response timed out."));
                else earliest = Math.Min(earliest, call.Deadline);
            }
            _nextWake = 0;
            if (earliest != long.MaxValue) WakeAt(now, earliest);
        }
    }

    internal bool Deliver(FrameHeader header, byte[] frame)
    {
        lock (_gate)
            return _count != 0 && _slots[Find(header.RpcId)] is { } call && call.TryComplete(new RpcReply(header, frame), null);
    }

    internal void Fail(RpcCall call, Exception error)
    {
        lock (_gate) call.TryComplete(default, error);
    }

    internal void End(RpcCall call, bool received)
    {
        // An in-flight cancellation callback also takes the lock. Join before recycling.
        call.Cancellation.Dispose();
        lock (_gate)
        {
            Remove(call.Id);
            call.Reset(received);
            if (!_closed) { call.NextFree = _free; _free = call; }
        }
    }

    internal void Close()
    {
        lock (_gate)
        {
            _closed = true;
            _timer?.Dispose();
            _free = null;
            foreach (var call in _slots) call?.TryComplete(default, new IOException("Session disconnected."));
        }
    }
}