using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using LuminNet.Enum;
using LuminNet.Log;
using LuminNet.Transport;
using LuminPack.Option;
using LuminThread;

namespace LuminNet;

public static class LuminNetwork
{
    private static ILog? _log;
    private static readonly List<LuminNetChannel> _serverChannels = new();
    private static readonly object _serverChannelsLock = new();
    private static CancellationTokenSource _cts = new();

    /// <summary>Dispatches a received frame to the appropriate handler. Registered by the source generator.</summary>
    public static Func<Session, int, Stream, LuminTask>? SessionDispatch;

    /// <summary>Dispatches a forwarded RPC on the Gate node. Registered by the source generator.</summary>
    public static Func<Session, Session, int, int, byte[], int, LuminTask>? ForwardedRpcDispatch;

    /// <summary>All active sessions keyed by SessionId or user-assigned alias.</summary>
    public static ConcurrentDictionary<string, Session> Sessions { get; } = new();

    public static LuminPackSerializerOption SerializerOption { get; private set; } = new()
    {
        StringEncoding  = LuminPackStringEncoding.UTF8,
        StringRecording = LuminPackStringRecording.Length
    };

    public static string LocalHost { get; private set; } = "0.0.0.0";
    public static int    LocalPort { get; private set; }

    public static TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(15);
    public static TimeSpan HeartbeatTimeout  { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Global RPC response timeout. Any SendRpc / SendRpcRaw / SendRpcForwarded call that does
    /// not receive a response within this window throws TimeoutException automatically.
    /// Set to TimeSpan.Zero to disable (default — no timeout).
    /// </summary>
    public static TimeSpan RpcTimeout { get; set; } = TimeSpan.Zero;

    /// <summary>
    /// Maximum accepted frame payload size, in bytes. Any inbound length prefix outside
    /// (0, MaxPayloadLength] is rejected before a single byte is allocated — this is the
    /// primary guard against a remote peer driving an out-of-memory / DoS via a forged
    /// length. Also bounds outgoing payloads (fail-fast on the sender). Default 4 MiB.
    /// </summary>
    public static int MaxPayloadLength { get; set; } = 4 * 1024 * 1024;

    /// <summary>Maximum byte length of a Forward/ForwardRpc target key. Default 1 KiB.</summary>
    public static int MaxKeyLength { get; set; } = 1024;

    /// <summary>
    /// Upper bound on concurrently tracked KCP conversations on a server. New conversations
    /// beyond this cap are dropped (and logged) to bound memory against UDP flooding.
    /// Default 4096.
    /// </summary>
    public static int MaxKcpSessions { get; set; } = 4096;

    /// <summary>
    /// When true (default), inbound KCP packets for an existing conversation must originate
    /// from the same source IP that established it; mismatched packets are dropped. This is an
    /// off-path injection defence, NOT a full cryptographic handshake — see CHANGES.md.
    /// </summary>
    public static bool KcpValidateSourceAddress { get; set; } = true;

    public static event Action<Session>?                   OnConnected;
    public static event Action<Session, DisconnectReason>? OnDisconnected;
    public static event Action<Session, Exception>?        OnError;

    public static void Listen(NetworkProtocol protocol, string host, int port)
    {
        LocalHost = host;
        LocalPort = port;
        var channel = CreateServerChannel(protocol);
        channel.Listen(host, port);
        lock (_serverChannelsLock) _serverChannels.Add(channel);
        StartHeartbeatLoop();
    }

    public static void Listen(string host, params (NetworkProtocol protocol, int port)[] endpoints)
    {
        LocalHost = host;
        foreach (var (protocol, port) in endpoints)
        {
            var channel = CreateServerChannel(protocol);
            channel.Listen(host, port);
            lock (_serverChannelsLock) _serverChannels.Add(channel);
        }
        StartHeartbeatLoop();
    }

    private static LuminNetChannel CreateServerChannel(NetworkProtocol protocol) => protocol switch
    {
        NetworkProtocol.Tcp       => new LuminNetTcpTransport(),
        NetworkProtocol.WebSocket => new LuminNetWebSocketTransport(),
        NetworkProtocol.Kcp       => new LuminNetKcpTransport(),
        _ => throw new NotSupportedException($"Protocol {protocol} is not yet supported.")
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Session Connect(NetworkProtocol protocol, string host, int port)
    {
        var session = Session.Connect(protocol, host, port);
        Sessions.TryAdd(session.SessionId, session);
        Log($"Connected to {host}:{port} \u2192 {session}");
        OnConnected?.Invoke(session);
        StartHeartbeatLoop();
        return session;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Session Connect(string alias, NetworkProtocol protocol, string host, int port)
    {
        var session = Session.Connect(protocol, host, port);
        Sessions.TryAdd(alias, session);
        Log($"Connected [{alias}] to {host}:{port} \u2192 {session}");
        OnConnected?.Invoke(session);
        StartHeartbeatLoop();
        return session;
    }

    public static async LuminTask<Session> ConnectAsync(NetworkProtocol protocol, string host, int port, CancellationToken ct = default)
    {
        var session = await Session.ConnectAsync(protocol, host, port, ct);
        Sessions.TryAdd(session.SessionId, session);
        Log($"Connected to {host}:{port} \u2192 {session}");
        OnConnected?.Invoke(session);
        StartHeartbeatLoop();
        return session;
    }

    public static async LuminTask<Session> ConnectAsync(string alias, NetworkProtocol protocol, string host, int port, CancellationToken ct = default)
    {
        var session = await Session.ConnectAsync(protocol, host, port, ct);
        Sessions.TryAdd(alias, session);
        Log($"Connected [{alias}] to {host}:{port} \u2192 {session}");
        OnConnected?.Invoke(session);
        StartHeartbeatLoop();
        return session;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Session? GetSession(string sessionIdOrAlias)
        => Sessions.TryGetValue(sessionIdOrAlias, out var s) ? s : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void OnSessionConnected(Session session)
    {
        Sessions.TryAdd(session.SessionId, session);
        Log($"Session connected: {session}");
        OnConnected?.Invoke(session);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void OnSessionDisconnected(Session session, DisconnectReason reason)
    {
        Sessions.TryRemove(session.SessionId, out _);
        Log($"Session disconnected [{reason}]: {session}");
        OnDisconnected?.Invoke(session, reason);
    }

    public static void KeepAlive()
    {
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; _cts.Cancel(); };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Shutdown();
        _cts.Token.WaitHandle.WaitOne();
        Shutdown();
    }

    public static void Shutdown()
    {
        _cts.Cancel();
        foreach (var session in Sessions.Values)
            session.Disconnect(DisconnectReason.Active);
        Sessions.Clear();

        LuminNetChannel[] channels;
        lock (_serverChannelsLock)
        {
            channels = _serverChannels.ToArray();
            _serverChannels.Clear();
        }
        foreach (var ch in channels) ch.Disconnect();

        _cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _heartbeatStarted, 0);
    }

    private static int _heartbeatStarted;

    private static void StartHeartbeatLoop()
    {
        if (Interlocked.CompareExchange(ref _heartbeatStarted, 1, 0) != 0) return;
        HeartbeatLoopAsync(_cts.Token).Forget();
    }

    private static async LuminTask HeartbeatLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await LuminTask.Delay((int)HeartbeatInterval.TotalMilliseconds, PlayerLoopTiming.DotNet, ct);

#if NET5_0_OR_GREATER
            long now = Environment.TickCount64;
#else
            long now = Environment.TickCount;
#endif
            long timeoutMs = (long)HeartbeatTimeout.TotalMilliseconds;

            foreach (var session in Sessions.Values)
            {
                if (!session.IsConnected) continue;

                if (now - session.GetLastPongTick() > timeoutMs)
                {
                    _log?.LogWarning($"Session timeout: {session}");
                    session.Disconnect(DisconnectReason.Timeout);
                    continue;
                }

                // Fire pings concurrently — one slow or blocked peer must not stall
                // liveness for every other session. A hard send failure disconnects
                // that session; a silently dead peer is caught by the pong-timeout above.
                PingOne(session, ct).Forget();
            }
        }
    }

    private static async LuminTask PingOne(Session session, CancellationToken ct)
    {
        try { await session.SendPingAsync(ct); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log?.LogWarning($"Ping failed, disconnecting {session}: {ex.Message}");
            session.Disconnect(DisconnectReason.Error);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void SetLog(ILog log) => _log = log;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void SetLocalAddress(string host, int port) { LocalHost = host; LocalPort = port; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void SetSerializeOption(LuminPackSerializerOption option) => SerializerOption = option;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Log(string msg) => _log?.Log(msg);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void LogWarning(string msg) => _log?.LogWarning(msg);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void LogError(string msg) => _log?.LogError(msg);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void WarnUnknownOpCode(int opCode) => _log?.LogWarning($"Unknown opCode={opCode}");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Register<T>(Func<Session, T, LuminTask> func)
    {
        Cache<T>.IsRegistered = true;
        Cache<T>.HandleFunc   = func;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void RegisterSync<T>(Action<Session, T> func)
    {
        SyncCache<T>.IsRegistered = true;
        SyncCache<T>.HandleFunc   = func;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void RegisterRpc<TRequest, TResponse>(Func<Session, TRequest, TResponse, LuminTask> func)
    {
        Cache<TRequest, TResponse>.IsRegistered = true;
        Cache<TRequest, TResponse>.HandleFunc   = func;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void RegisterSyncRpc<TRequest, TResponse>(Action<Session, TRequest, TResponse> func)
    {
        SyncRpcCache<TRequest, TResponse>.IsRegistered = true;
        SyncRpcCache<TRequest, TResponse>.HandleFunc   = func;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void RegisterDispatch(Func<Session, int, Stream, LuminTask> dispatch)
        => SessionDispatch = dispatch;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void RegisterForwardedRpcDispatch(Func<Session, Session, int, int, byte[], int, LuminTask> dispatch)
        => ForwardedRpcDispatch = dispatch;

    public static async LuminTask Handle<T>(Session session, T message)
    {
        if (!Cache<T>.IsRegistered) { _log?.LogWarning($"No handler for {typeof(T).FullName}"); return; }
        await Cache<T>.HandleFunc!(session, message);
    }

    public static async LuminTask Handle<TRequest, TResponse>(Session session, TRequest message, TResponse response)
    {
        if (!Cache<TRequest, TResponse>.IsRegistered) { _log?.LogWarning($"No RPC handler for ({typeof(TRequest).FullName}, {typeof(TResponse).FullName})"); return; }
        await Cache<TRequest, TResponse>.HandleFunc!(session, message, response);
    }

    private static class Cache<T>
    {
        public static bool IsRegistered;
        public static Func<Session, T, LuminTask>? HandleFunc;
    }

    private static class SyncCache<T>
    {
        public static bool IsRegistered;
        public static Action<Session, T>? HandleFunc;
    }

    private static class SyncRpcCache<TRequest, TResponse>
    {
        public static bool IsRegistered;
        public static Action<Session, TRequest, TResponse>? HandleFunc;
    }

    private static class Cache<TRequest, TResponse>
    {
        public static bool IsRegistered;
        public static Func<Session, TRequest, TResponse, LuminTask>? HandleFunc;
    }
}
