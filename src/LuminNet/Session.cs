using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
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
    public LuminNetChannel Channel       { get; private set; }
    public NetworkProtocol Protocol      { get; private set; }
    public IPEndPoint      RemoteEndPoint{ get; private set; }
    public Stream          Stream        => Channel.Stream;
    public SessionState    State         { get; private set; } = SessionState.Disconnected;
    public DateTime        ConnectedAt   { get; private set; }

    private long _lastPingTick;
    private long _lastPongTick;

    private int _rpcIdSeed;

    private readonly ConcurrentDictionary<int, ILuminNetRpcState> _pendingRpcs = new();

    private int _disconnectGuard;
    private int _disposed;

    public static Session Connect(NetworkProtocol protocol, string host, int port)
    {
        var s = new Session { State = SessionState.Connecting };
        var ch = CreateChannel(protocol);
        ch.Connect(host, port);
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

    public static async LuminTask<Session> ConnectAsync(
        NetworkProtocol protocol, string host, int port,
        CancellationToken ct = default)
    {
        var s = new Session { State = SessionState.Connecting };
        var ch = CreateChannel(protocol);
        await ch.ConnectAsync(host, port, ct);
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

    internal static Session FromAccepted(TcpClient client, System.Security.Cryptography.X509Certificates.X509Certificate2? cert = null)
    {
        var s = new Session { State = SessionState.Connecting };
        var ch = LuminNetTcpTransport.FromAccepted(client, cert);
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
        LuminNetwork.Sessions.TryRemove(SessionId, out _);
        SessionId = alias;
        LuminNetwork.Sessions.TryAdd(alias, this);
    }

    public void Disconnect(DisconnectReason reason = DisconnectReason.Active)
    {
        if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0) return;
        State = SessionState.Disconnecting;
        // Fire the callback before closing the channel so handlers can still
        // inspect the session. (Sending on a closing stream is best-effort.)
        if (Interlocked.CompareExchange(ref _disconnectGuard, 1, 0) == 0)
            LuminNetwork.OnSessionDisconnected(this, reason);
        // Wake every pending RPC so callers fail fast instead of hanging forever.
        FaultPendingRpcs(reason);
        Channel?.Disconnect();
        State = SessionState.Disconnected;
    }

    private void FaultPendingRpcs(DisconnectReason reason)
    {
        if (_pendingRpcs.IsEmpty) return;
        string msg = $"session disconnected ({reason})";
        foreach (var kv in _pendingRpcs)
            if (_pendingRpcs.TryRemove(kv.Key, out var s))
                s.Fault(msg);
    }

    public async LuminTask Send<TRequest>(TRequest message, int opCode)
        => await LuminNetFrameWriter.WriteMessageAsync(Stream, opCode, message);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public async LuminTask Handle<TRequest>(TRequest message)
        => await LuminNetwork.Handle(this, message);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public async LuminTask Handle<TRequest, TResponse>(TRequest message, TResponse response)
        => await LuminNetwork.Handle(this, message, response);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int NextRpcId() => Interlocked.Increment(ref _rpcIdSeed);

    public async LuminTask<TResponse> SendRpc<TRequest, TResponse>(TRequest message, int opCode)
    {
        int rpcId = NextRpcId();
        var state = LuminNetRpcStatePool<TResponse>.Create();
        _pendingRpcs.TryAdd(rpcId, state);
        try
        {
            await LuminNetFrameWriter.WriteRpcAsync(Stream, opCode, rpcId, message);
            return await AwaitRpc(state, opCode, "RPC");
        }
        finally
        {
            _pendingRpcs.TryRemove(rpcId, out _);
            LuminNetRpcStatePool<TResponse>.Return(state);
        }
    }

    public async LuminTask<TResponse> SendRpcRaw<TResponse>(int opCode, byte[] rawReq, int rawReqLen)
    {
        int rpcId = NextRpcId();
        var state = LuminNetRpcStatePool<TResponse>.Create();
        _pendingRpcs.TryAdd(rpcId, state);
        try
        {
            int total = 12 + rawReqLen;
            var frame = ArrayPool<byte>.Shared.Rent(total);
            try
            {
                BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0), opCode);
                BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), rpcId);
                BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(8), rawReqLen);
                rawReq.AsSpan(0, rawReqLen).CopyTo(frame.AsSpan(12));
                await Stream.WriteAsync(frame, 0, total);
                await Stream.FlushAsync();
            }
            finally { ArrayPool<byte>.Shared.Return(frame); }
            return await AwaitRpc(state, opCode, "RpcRaw");
        }
        finally
        {
            _pendingRpcs.TryRemove(rpcId, out _);
            LuminNetRpcStatePool<TResponse>.Return(state);
        }
    }

    public async LuminTask<TResponse> SendRpcForwarded<TRequest, TResponse>(TRequest message, int opCode, string targetKey)
    {
        int rpcId = NextRpcId();
        var state = LuminNetRpcStatePool<TResponse>.Create();
        _pendingRpcs.TryAdd(rpcId, state);
        try
        {
            await LuminNetFrameWriter.WriteForwardRpcMessageAsync(Stream, targetKey, opCode, rpcId, message);
            return await AwaitRpc(state, opCode, "ForwardedRpc");
        }
        finally
        {
            _pendingRpcs.TryRemove(rpcId, out _);
            LuminNetRpcStatePool<TResponse>.Return(state);
        }
    }

    // Shared completion logic: a single wake mechanism (state.Source.Set) plus a
    // single-owner transition flag means a result, a timeout, and a disconnect can
    // never corrupt each other around the pooled state.
    private static async LuminTask<TResponse> AwaitRpc<TResponse>(
        LuminNetRpcState<TResponse> state, int opCode, string kind)
    {
        try { await state.Source.WaitAsync(state.WaitToken); }
        catch (OperationCanceledException)
        {
            if (state.Fault("timeout"))
                throw new TimeoutException(
                    $"{kind} opCode={opCode} timed out after {LuminNetwork.RpcTimeout.TotalMilliseconds}ms.");
            // A response arrived at the same instant as the timeout — use it.
        }
        if (state.Faulted)
            throw new IOException($"{kind} opCode={opCode} failed: {state.FaultReason ?? "session closed"}.");
        return state.Item1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void CompleteRpc<T>(int rpcId, T response)
    {
        if (_pendingRpcs.TryRemove(rpcId, out var box) && box is LuminNetRpcState<T> state)
            state.TrySetResult(response);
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

    internal async LuminTask SendPingAsync(CancellationToken ct)
    {
        switch (Channel)
        {
            case LuminNetTcpTransport       tcp: await tcp.SendPingAsync(ct); break;
            case LuminNetWebSocketTransport ws:  await ws.SendPingAsync(ct);  break;
            case LuminNetKcpTransport       kcp: await kcp.SendPingAsync(ct); break;
        }
    }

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
