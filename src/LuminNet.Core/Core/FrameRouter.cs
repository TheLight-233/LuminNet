using System.Buffers;
using LuminNet.Enum;
using LuminNet.Utility;
using LuminThread;

namespace LuminNet;

internal static class FrameRouter
{
    private static readonly byte[] Ping = Control(FrameKind.Ping);
    private static readonly byte[] Pong = Control(FrameKind.Pong);

    private static byte[] Control(FrameKind kind)
    {
        var bytes = new byte[FrameHeader.Size];
        new FrameHeader(kind, 0, 0, 0).Write(bytes);
        return bytes;
    }

    internal static async LuminTask SendPingAsync(Stream stream, CancellationToken ct)
        => await stream.WriteAsync(Ping.AsMemory(), ct);

    internal static async LuminTask ReceiveAsync(Session session, Stream stream, CancellationToken ct)
    {
        var input = new BufferedFrameReader(stream);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var header = await input.ReadHeaderAsync(ct);
                if (header.Kind == FrameKind.Pong) { session.UpdateLastPong(); continue; }
                if (header.Kind == FrameKind.Ping)
                {
                    session.UpdateLastPing();
                    await stream.WriteAsync(Pong.AsMemory(), ct);
                    continue;
                }

                string? route = null;
                if (header.Kind is FrameKind.ForwardMessage or FrameKind.ForwardRequest)
                    route = await input.ReadForwardKeyAsync(ct);

                if (header.Kind is FrameKind.Request or FrameKind.Message &&
                    session.Handlers.TryDispatchBuffered(session, header, input)) continue;

                // Leave header space so either direction of a relay can rewrite only the envelope.
                var frame = ArrayPool<byte>.Shared.Rent(FrameHeader.Size + header.Length);
                bool transferred = false;
                try
                {
                    await input.ReadAsync(frame, FrameHeader.Size, header.Length, ct);
                    if (header.Kind is FrameKind.Response or FrameKind.Error)
                        transferred = session.Pending.Deliver(header, frame);
                    else if (route != null)
                        await ForwardAsync(session, route, header, frame, ct);
                    else
                    {
                        transferred = session.Handlers.TryDispatch(session, header, frame);
                        if (!transferred && header.RpcId != 0) await SendErrorAsync(session, header);
                        else if (!transferred) throw new IOException("Session handler queue is full.");
                    }
                }
                finally { if (!transferred) ArrayPool<byte>.Shared.Return(frame); }
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        catch (EndOfStreamException) { session.Disconnect(DisconnectReason.RemoteClose); }
        catch (Exception ex)
        {
            try { LuminNetwork.ReportError(session, ex); }
            finally { session.Disconnect(DisconnectReason.Error); }
        }
    }

    private static async LuminTask ForwardAsync(Session client, string route, FrameHeader header, byte[] frame, CancellationToken ct)
    {
        Session? target = null;
        RpcCall? call = null;
        try
        {
            if (LuminNetwork.AuthorizeForwarding is { } authorize && !authorize(client, route))
                throw new IOException("Forwarding is not authorized for this session and route.");
            target = LuminNetwork.GetSession(route);
            if (target == null || !target.IsConnected) throw new IOException("No connected session for the requested route.");
            if (header.Kind == FrameKind.ForwardRequest) call = target.Pending.Begin();
            var outgoing = new FrameHeader(call == null ? FrameKind.Message : FrameKind.Request,
                header.OpCode, call?.Id ?? 0, header.Length);
            // A client cancellation must not truncate a frame on a shared backend connection.
            try { await LuminNetFrameWriter.WriteRawAsync(target.Stream, outgoing, frame); }
            catch (Transport.SendQueueFullException) { throw; }
            catch { target.Disconnect(DisconnectReason.Error); throw; }
            if (call != null)
                RelayReplyAsync(client, target, header, call, ct).Forget();
        }
        catch (Exception ex)
        {
            if (call != null) target!.Pending.End(call, false);
            LuminNetwork.ReportError(client, ex);
            if (header.RpcId != 0) await SendErrorAsync(client, header);
        }
    }

    private static async LuminTask RelayReplyAsync(Session client, Session target, FrameHeader request, RpcCall call, CancellationToken ct)
    {
        bool received = false;
        try
        {
            await call.WaitForReplyAsync(ct);
            var reply = call.Reply;
            received = true;
            try
            {
                var outgoing = new FrameHeader(reply.Header.Kind, reply.Header.OpCode, request.RpcId, reply.Header.Length);
                await LuminNetFrameWriter.WriteRawAsync(client.Stream, outgoing, reply.Buffer, ct);
            }
            finally { reply.Release(); }
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            LuminNetwork.ReportError(client, ex);
            await SendErrorAsync(client, request);
        }
        finally { target.Pending.End(call, received); }
    }

    internal static async LuminTask SendErrorAsync(Session client, FrameHeader request)
    {
        var bytes = ArrayPool<byte>.Shared.Rent(FrameHeader.Size);
        try
        {
            await LuminNetFrameWriter.WriteRawAsync(client.Stream, new FrameHeader(FrameKind.Error, request.OpCode, request.RpcId, 0), bytes);
        }
        catch (Exception) { client.Disconnect(DisconnectReason.Error); }
        finally { ArrayPool<byte>.Shared.Return(bytes); }
    }
}
