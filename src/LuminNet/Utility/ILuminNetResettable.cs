namespace LuminNet;

/// <summary>
/// Implement on a pooled message/response type that holds state which is NOT fully
/// overwritten by deserialization (e.g. collections, rented buffers). LuminNetMessagePool
/// calls Reset() before returning the instance to the pool so no stale data leaks between
/// sessions. Plain data messages whose fields are entirely overwritten on the next
/// Deserialize do not need to implement this.
/// </summary>
public interface ILuminNetResettable
{
    void Reset();
}
