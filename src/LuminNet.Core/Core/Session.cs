using System;
using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using LuminNet.Enum;
using LuminNet.Transport;
using LuminNet.Utility;
using LuminThread;

namespace LuminNet;

// NOTE: Session is intentionally NOT pooled. A connection-scoped object that is
// recycled while its receive loop may still deliver late callbacks leads to
// "aliasing" bugs (a stale loop mutating a session that now belongs to a different
// connection) and finalizer-resurrection hazards. Sessions are low-churn (one per
// connection), so correctness wins over reuse here. High-churn pooling still applies
// to per-message buffers and RPC state.
public sealed class Session : IDisposable, IAsyncDisposable
{
    public string          SessionId     { get; private set; } = string.Empty;
    public LuminNetChannel Channel       { get; private set; } = null!;
    public NetworkProtocol Protocol      { get; private set; }
    public IPEndPoint      RemoteEndPoint{ get; private set; } = null!;
    public Stream          Stream        => Channel.Stream;
    public SessionState    State         { get; private set; } = SessionState.Disconnected;
    public DateTime        ConnectedAt   { get; private set; }

    private long _lastPingTick;
    private long _lastPongTick;

    internal readonly RpcTable Pending = new();
    internal readonly HandlerQueue Handlers = new();

    internal readonly object IdentityLock = new();
    private int _disposed;

    public static Session Connect(NetworkProtocol protocol, string host, int port)
    {
        var s = new Session { State = SessionState.Connecting };
        var ch = CreateChannel(protocol);
        try { ch.Connect(host, port); }
        catch { ch.Disconnect(); throw; }
        s.Channel        = ch;
        s.Protocol       = protocol;
        s.RemoteEndPoint = ch.RemoteEndPoint ?? SafeResolve(host, port);
        s.SessionId      = GenerateSessionId();
        s.ConnectedAt    = DateTime.UtcNow;
        SetTicks(s);
        s.State          = SessionState.Connected;
        ch.StartReceive(s);
        return s;
    }

    public static LuminTask<Session> ConnectAsync(NetworkProtocol protocol, string host, int port, CancellationToken ct = default)
        => ConnectAsync(protocol, host, port, ct, null);

    internal static async LuminTask<Session> ConnectAsync(
        NetworkProtocol protocol, string host, int port,
        CancellationToken ct, RpcService? service)
    {
        var s = new Session { State = SessionState.Connecting };
        var ch = CreateChannel(protocol);
        ch.Service = service;
        try { await ch.ConnectAsync(host, port, ct); }
        catch { ch.Disconnect(); throw; }
        s.Channel        = ch;
        s.Protocol       = protocol;
        s.RemoteEndPoint = ch.RemoteEndPoint ?? SafeResolve(host, port);
        s.SessionId      = GenerateSessionId();
        s.ConnectedAt    = DateTime.UtcNow;
        SetTicks(s);
        s.State          = SessionState.Connected;
        ch.StartReceive(s);
        return s;
    }

    internal static Session FromAccepted(TcpClient client, System.Security.Cryptography.X509Certificates.X509Certificate2? cert = null, RpcService? service = null)
    {
        var s = new Session { State = SessionState.Connecting };
        var ch = LuminNetTcpTransport.FromAccepted(client, cert);
        ch.Service = service;
        s.Channel        = ch;
        s.Protocol       = NetworkProtocol.Tcp;
        s.RemoteEndPoint = client.Client.RemoteEndPoint as IPEndPoint ?? new IPEndPoint(IPAddress.None, 0);
        s.SessionId      = GenerateSessionId();
        s.ConnectedAt    = DateTime.UtcNow;
        SetTicks(s);
        s.State          = SessionState.Connected;
        ch.StartReceive(s);
        return s;
    }

    internal static Session FromAcceptedWebSocket(LuminNetWebSocketTransport channel, IPEndPoint remoteEp)
    {
        var s = new Session { State = SessionState.Connecting };
        s.Channel        = channel;
        s.Protocol       = NetworkProtocol.WebSocket;
        s.RemoteEndPoint = remoteEp;
        s.SessionId      = GenerateSessionId();
        s.ConnectedAt    = DateTime.UtcNow;
        SetTicks(s);
        s.State          = SessionState.Connected;
        channel.StartReceive(s);
        return s;
    }

    internal static Session FromAcceptedKcp(LuminNetKcpTransport channel, IPEndPoint remoteEp)
    {
        var s = new Session { State = SessionState.Connecting };
        s.Channel        = channel;
        s.Protocol       = NetworkProtocol.Kcp;
        s.RemoteEndPoint = remoteEp;
        s.SessionId      = GenerateSessionId();
        s.ConnectedAt    = DateTime.UtcNow;
        SetTicks(s);
        s.State          = SessionState.Connected;
        channel.StartReceive(s);
        return s;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetTicks(Session s)
    {
#if NET5_0_OR_GREATER
        s._lastPingTick = Environment.TickCount64;
        s._lastPongTick = Environment.TickCount64;
#else
        s._lastPingTick = Environment.TickCount;
        s._lastPongTick = Environment.TickCount;
#endif
    }

    private static LuminNetChannel CreateChannel(NetworkProtocol protocol) => protocol switch
    {
        NetworkProtocol.Tcp       => new LuminNetTcpTransport(),
        NetworkProtocol.WebSocket => new LuminNetWebSocketTransport(),
        NetworkProtocol.Kcp       => new LuminNetKcpTransport(),
        _ => throw new ArgumentOutOfRangeException(nameof(protocol), protocol, null)
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string GenerateSessionId() => Guid.NewGuid().ToString("N");

    // Best-effort resolution for the informational RemoteEndPoint when the transport
    // can't supply one. Accepts a literal IP or a DNS name.
    private static IPEndPoint SafeResolve(string host, int port)
    {
        if (IPAddress.TryParse(host, out var ip)) return new IPEndPoint(ip, port);
        try
        {
            var addrs = Dns.GetHostAddresses(host);
            if (addrs.Length > 0) return new IPEndPoint(addrs[0], port);
        }
        catch { /* fall through to a sentinel */ }
        return new IPEndPoint(IPAddress.None, port);
    }

    public void SetAlias(string alias)
    {
        if (string.IsNullOrEmpty(alias)) throw new ArgumentException("A session alias is required.", nameof(alias));
        lock (IdentityLock)
        {
            if (!IsConnected) throw new IOException("Session disconnected.");
            if (!LuminNetwork.Sessions.TryAdd(alias, this) && LuminNetwork.GetSession(alias) != this)
                throw new InvalidOperationException($"Session alias '{alias}' is already in use.");
            if (alias != SessionId) LuminNetwork.RemoveSession(SessionId, this);
            SessionId = alias;
        }
    }

    public void Disconnect(DisconnectReason reason = DisconnectReason.Active)
    {
        if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0) return;
        State = SessionState.Disconnecting;
        // Fire the callback before closing the channel so handlers can still
        // inspect the session. (Sending on a closing stream is best-effort.)
        Pending.Close();
        Handlers.Close();
        try
        {
            LuminNetwork.OnSessionDisconnected(this, reason);
        }
        finally
        {
            Channel?.Disconnect();
            State = SessionState.Disconnected;
        }
    }

    public LuminTask Send<TRequest>(TRequest message, int opCode)
        => LuminNetFrameWriter.WriteMessageAsync(Stream, opCode, message);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public LuminTask Handle<TRequest>(TRequest message)
        => LuminNetwork.Handle(this, message);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public LuminTask Handle<TRequest, TResponse>(TRequest message, TResponse response)
        => LuminNetwork.Handle(this, message, response);

    public LuminTask<TResponse> SendRpc<TRequest, TResponse>(TRequest message, int opCode)
        => SendRpc<TRequest, TResponse, RegisteredCodec<TRequest>, RegisteredCodec<TResponse>>(
            message, opCode, ResponseCode<TResponse>.Value);

    public LuminTask<TResponse> SendRpcForwarded<TRequest, TResponse>(TRequest message, int opCode, string targetKey)
        => SendRpc<TRequest, TResponse, RegisteredCodec<TRequest>, RegisteredCodec<TResponse>>(
            message, opCode, ResponseCode<TResponse>.Value, targetKey);

    private static class ResponseCode<T>
    {
        internal static readonly int Value = LuminNetOpCodeHelper.GetRespOpCodeByShortName<T>();
    }

    public LuminTask<TResponse> SendRpc<TRequest, TResponse, TRequestCodec, TResponseCodec>(
        TRequest message, int opCode, int responseOpCode, string? targetKey = null, TResponse reuse = default!)
        where TRequestCodec : struct, ILuminNetCodec<TRequest>
        where TResponseCodec : struct, ILuminNetCodec<TResponse>
        => Call<TRequest, TResponse, TRequestCodec, TResponseCodec>(
            in message, opCode, responseOpCode, targetKey, default, reuse);

    // Encoding consumes the request synchronously. Only the write receipt and response
    // state cross the asynchronous boundary, even for a large request struct.
    public LuminTask<TResponse> Call<TRequest, TResponse, TRequestCodec, TResponseCodec>(
        in TRequest message, int opCode, int responseOpCode, string? targetKey = null,
        CancellationToken cancellationToken = default, TResponse reuse = default!)
        where TRequestCodec : struct, ILuminNetCodec<TRequest>
        where TResponseCodec : struct, ILuminNetCodec<TResponse>
    {
        cancellationToken.ThrowIfCancellationRequested();
        var call = Pending.Begin();
        RpcResult<TResponse, TResponseCodec> operation;
        LuminTask<TResponse> result;
        try { result = RpcResult<TResponse, TResponseCodec>.Rent(Pending, call, responseOpCode, reuse, cancellationToken, out operation); }
        catch { Pending.End(call, false); throw; }
        try
        {
            operation.StartWrite(LuminNetFrameWriter.WriteAsync<TRequest, TRequestCodec>(Stream,
                targetKey == null ? FrameKind.Request : FrameKind.ForwardRequest, opCode, call.Id, targetKey, in message));
        }
        catch (Exception ex) { operation.WriteFailed(ex); }
        return result;
    }

    public async LuminTask<TResponse> SendRpcRaw<TResponse>(int opCode, byte[] rawReq, int rawReqLen)
    {
        if (opCode < 0) throw new ArgumentOutOfRangeException(nameof(opCode));
        FrameHeader.ValidateLength(rawReqLen);
        var payload = rawReq.AsMemory(0, rawReqLen);
        var call = Pending.Begin();
        bool received = false;
        try
        {
            var buffer = ArrayPool<byte>.Shared.Rent(FrameHeader.Size + rawReqLen);
            try
            {
                payload.Span.CopyTo(buffer.AsSpan(FrameHeader.Size));
                await LuminNetFrameWriter.WriteRawAsync(Stream, new FrameHeader(FrameKind.Request, opCode, call.Id, rawReqLen), buffer);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
            await call.WaitForReplyAsync();
            var reply = call.Reply;
            received = true;
            return Decode<TResponse, RegisteredCodec<TResponse>>(reply, ResponseCode<TResponse>.Value, default!);
        }
        finally { Pending.End(call, received); }
    }

    internal static T Decode<T, TCodec>(RpcReply reply, int expected, T reuse) where TCodec : struct, ILuminNetCodec<T>
    {
        try
        {
            if (reply.Header.Kind == FrameKind.Error) throw new IOException($"Remote RPC {reply.Header.OpCode} failed.");
            if (reply.Header.OpCode != expected) throw new InvalidDataException($"Unexpected response opcode {reply.Header.OpCode}, expected {expected}.");
            LuminNetCodec<T>.Read<TCodec>(reply.Buffer.AsSpan(FrameHeader.Size, reply.Header.Length), ref reuse);
            return reuse;
        }
        finally { reply.Release(); }
    }

#if NET5_0_OR_GREATER
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void UpdateLastPing() => Interlocked.Exchange(ref _lastPingTick, Environment.TickCount64);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void UpdateLastPong() => Interlocked.Exchange(ref _lastPongTick, Environment.TickCount64);
#else
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void UpdateLastPing() => Interlocked.Exchange(ref _lastPingTick, Environment.TickCount);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void UpdateLastPong() => Interlocked.Exchange(ref _lastPongTick, Environment.TickCount);
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal long GetLastPongTick() => Interlocked.Read(ref _lastPongTick);

    internal LuminTask SendPingAsync(CancellationToken ct) => FrameRouter.SendPingAsync(Stream, ct);

    public bool IsConnected => State == SessionState.Connected && _disposed == 0;

    public override string ToString()
    {
        var id      = SessionId;
        var shortId = id.Length >= 8 ? id[..8] : id;
        return $"Session[{shortId}/{Protocol}] {RemoteEndPoint}";
    }

    public void Dispose() => Disconnect(DisconnectReason.Active);

    public ValueTask DisposeAsync()
    {
        Disconnect(DisconnectReason.Active);
#if NET5_0_OR_GREATER
        return ValueTask.CompletedTask;
#else
        return new ValueTask(Task.CompletedTask);
#endif
    }
}
