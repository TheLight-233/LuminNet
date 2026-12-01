using System.Runtime.ExceptionServices;
using LuminThread;

namespace LuminNet.Utility;

// The owner serializes WaitUnderLock, Publish and recycling. Rent a LuminTask slot
// only when the consumer actually waits. Publishing a slot may invoke user code,
// so the winner queues this reusable work item and releases the owner's lock.
internal abstract class NetworkCompletion
#if NET8_0_OR_GREATER
    : IThreadPoolWorkItem
#endif
{
    private ulong _handle;
    private Exception? _error;
    private bool _waiting;
    private Action<Exception?>? _callback;
    protected internal volatile bool IsCompleted;

    internal LuminTask WaitUnderLock()
    {
        if (!IsCompleted)
        {
            if (_waiting) throw new InvalidOperationException("Multiple network waiters.");
            var task = LuminTaskSource.Create(out _handle);
            _waiting = true;
            return task;
        }
        var error = _error;
        AfterSignal();
        if (error != null) ExceptionDispatchInfo.Capture(error).Throw();
        return LuminTask.CompletedTask();
    }

    internal bool SubscribeUnderLock(Action<Exception?> callback, out Exception? error)
    {
        error = _error;
        if (IsCompleted) return false;
        if (_waiting) throw new InvalidOperationException("Multiple network waiters.");
        _callback = callback;
        _waiting = true;
        return true;
    }

    protected void Publish(Exception? error)
    {
        _error = error;
        IsCompleted = true;
        if (!_waiting) return;
#if NET8_0_OR_GREATER
        ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
#else
        ThreadPool.UnsafeQueueUserWorkItem(static s => ((NetworkCompletion)s!).Execute(), this);
#endif
    }

    public void Execute()
    {
        var handle = _handle;
        var error = _error;
        if (_callback is { } callback)
        {
            callback(error);
            return;
        }
        AfterSignal();
        if (error == null) LuminTaskSource.SetResult(handle);
        else LuminTaskSource.SetException(handle, error);
    }

    protected virtual void AfterSignal() { }

    protected void ResetCompletion()
    {
        _callback = null;
        _waiting = false;
        _error = null;
        _handle = default;
        IsCompleted = false;
    }
}