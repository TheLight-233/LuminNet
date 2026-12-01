using System.Buffers;
using LuminThread;

namespace LuminNet;

// The reader stays available for replies (including a nested RPC on the same connection).
// Fast path: an idle handler starts on the reader and may finish before TryDispatch returns.
internal sealed class HandlerQueue
{
    private readonly Queue<(FrameHeader header, byte[] bytes)> _waiting = new();
    private int _running;
    private long _waitingBytes;
    private bool _closed;

    internal bool TryDispatchBuffered(Session session, FrameHeader header, BufferedFrameReader reader)
    {
        if (reader.Available < header.Length) return false;
        lock (_waiting)
        {
            if (_closed || _running >= LuminNetwork.MaxConcurrentHandlers) return false;
            ++_running;
        }
        DrainAsync(session, header, Dispatch(session, header, reader.Consume(header.Length))).Forget();
        return true;
    }

    internal bool TryDispatch(Session session, FrameHeader header, byte[] bytes)
    {
        lock (_waiting)
        {
            if (_closed) return false;
            if (_running >= LuminNetwork.MaxConcurrentHandlers)
            {
                if (_waiting.Count >= LuminNetwork.MaxQueuedHandlers ||
                    _waitingBytes + bytes.Length > LuminNetwork.MaxQueuedHandlerBytes) return false;
                _waiting.Enqueue((header, bytes));
                _waitingBytes += bytes.Length;
                return true;
            }
            ++_running;
        }
        DrainAsync(session, header, DispatchOwned(session, header, bytes)).Forget();
        return true;
    }

    private static LuminTask Dispatch(Session session, FrameHeader header, ReadOnlySpan<byte> payload)
    {
        try
        {
            if (session.Channel?.Service is { } service)
                return service.Dispatch(session, header.OpCode, header.RpcId, payload);
            var handler = LuminNetwork.SessionDispatch ?? throw new InvalidOperationException("Bind an RPC service or initialize the generated protocol.");
            return handler(session, header.OpCode, header.RpcId, payload);
        }
        catch (Exception ex)
        {
            LuminNetwork.ReportError(session, ex);
            return header.RpcId != 0 && session.IsConnected
                ? FrameRouter.SendErrorAsync(session, header) : LuminTask.CompletedTask();
        }
    }

    private static LuminTask DispatchOwned(Session session, FrameHeader header, byte[] bytes)
    {
        try { return Dispatch(session, header, bytes.AsSpan(FrameHeader.Size, header.Length)); }
        finally { ArrayPool<byte>.Shared.Return(bytes); }
    }

    private async LuminTask DrainAsync(Session session, FrameHeader header, LuminTask work)
    {
        byte[]? bytes = null;
        while (true)
        {
            try
            {
                if (bytes == null) await work;
                else await DispatchOwned(session, header, bytes);
            }
            catch (Exception ex)
            {
                LuminNetwork.ReportError(session, ex);
                if (header.RpcId != 0 && session.IsConnected) await FrameRouter.SendErrorAsync(session, header);
            }
            lock (_waiting)
            {
                if (_waiting.Count == 0)
                {
                    --_running;
                    return;
                }
                (header, bytes) = _waiting.Dequeue();
                _waitingBytes -= bytes.Length;
            }
        }
    }

    internal void Close()
    {
        lock (_waiting)
        {
            _closed = true;
            while (_waiting.Count != 0) ArrayPool<byte>.Shared.Return(_waiting.Dequeue().bytes);
            _waitingBytes = 0;
        }
    }
}
