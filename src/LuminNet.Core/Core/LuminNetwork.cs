using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using LuminNet.Enum;
using LuminNet.Log;
using LuminNet.Transport;

using LuminThread;

namespace LuminNet;

public delegate LuminTask LuminNetDispatchHandler(Session session, int opCode, int rpcId, ReadOnlySpan<byte> payload);

public static class LuminNetwork
{
    private static ILog? _log;
    private static readonly List<LuminNetChannel> _serverChannels = new();
    private static readonly object _serverChannelsLock = new();
    private static CancellationTokenSource _cts = new();

    /// <summary>Dispatches a received frame to the appropriate handler. Registered by the source generator.</summary>
    public static LuminNetDispatchHandler? SessionDispatch { get; private set; }

    /// <summary>All active sessions keyed by SessionId or user-assigned alias.</summary>
    public static ConcurrentDictionary<string, Session> Sessions { get; } = new();

    public static int MaxPendingRpcs { get; set; } = 4096;
    private static int _maxConcurrentHandlers = 1;
    public static int MaxConcurrentHandlers
    {
        get => Volatile.Read(ref _maxConcurrentHandlers);
        set => Volatile.Write(ref _maxConcurrentHandlers, value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(value)));
    }
    public static int MaxQueuedHandlers { get; set; } = 128;

    /// <summary>Maximum pooled buffer capacity retained by waiting handlers per session. Default 16 MiB.</summary>
    public static int MaxQueuedHandlerBytes { get; set; } = 16 * 1024 * 1024;

    /// <summary>Optional session and route authorization policy for forwarded frames. Null preserves unrestricted routing.</summary>
    public static Func<Session, string, bool>? AuthorizeForwarding { get; set; }

    /// <summary>Maximum additional encoded TCP bytes waiting behind an active socket write.</summary>
    public static int MaxQueuedSendBytes { get; set; } = 16 * 1024 * 1024;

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
    /// [0, MaxPayloadLength] is rejected before a single byte is allocated — this is the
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
    /// from the source IP that established it.
    /// </summary>
    public static bool KcpValidateSourceAddress { get; set; } = true;

    public static event Action<Session>?                   OnConnected;
    public static event Action<Session, DisconnectReason>? OnDisconnected;
    public static event Action<Session, Exception>?        OnError;

    internal static void ReportError(Session session, Exception ex)
    {
        try
        {
            _log?.LogError($"{session}: {ex.Message}");
            OnError?.Invoke(session, ex);
        }
        catch (Exception listenerError) { System.Diagnostics.Trace.TraceError(listenerError.ToString()); }
    }

    public static void Listen(NetworkProtocol protocol, string host, int port) => Listen(protocol, host, port, null);

    public static void Listen(NetworkProtocol protocol, string host, int port, RpcService? service)
    {
        LocalHost = host;
        LocalPort = port;
        var channel = CreateServerChannel(protocol);
        channel.Service = service;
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
        session.SetAlias(session.SessionId);
        Log($"Connected to {host}:{port} \u2192 {session}");
        OnConnected?.Invoke(session);
        StartHeartbeatLoop();
        return session;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Session Connect(string alias, NetworkProtocol protocol, string host, int port)
    {
        var session = Session.Connect(protocol, host, port);
        try { session.SetAlias(alias); }
        catch { session.Disconnect(); throw; }
        Log($"Connected [{alias}] to {host}:{port} \u2192 {session}");
        OnConnected?.Invoke(session);
        StartHeartbeatLoop();
        return session;
    }

    public static LuminTask<Session> ConnectAsync(NetworkProtocol protocol, string host, int port, CancellationToken ct = default)
        => ConnectAsync(protocol, host, port, ct, null);

    public static async LuminTask<Session> ConnectAsync(NetworkProtocol protocol, string host, int port, CancellationToken ct, RpcService? service)
    {
        var session = await Session.ConnectAsync(protocol, host, port, ct, service);
        session.SetAlias(session.SessionId);
        Log($"Connected to {host}:{port} \u2192 {session}");
        OnConnected?.Invoke(session);
        StartHeartbeatLoop();
        return session;
    }

    public static async LuminTask<Session> ConnectAsync(string alias, NetworkProtocol protocol, string host, int port, CancellationToken ct = default)
    {
        var session = await Session.ConnectAsync(protocol, host, port, ct);
        try { session.SetAlias(alias); }
        catch { session.Disconnect(); throw; }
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
        lock (session.IdentityLock)
        {
            if (!session.IsConnected) return;
            Sessions.TryAdd(session.SessionId, session);
        }
        Log($"Session connected: {session}");
        OnConnected?.Invoke(session);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void OnSessionDisconnected(Session session, DisconnectReason reason)
    {
        lock (session.IdentityLock) RemoveSession(session.SessionId, session);
        Log($"Session disconnected [{reason}]: {session}");
        OnDisconnected?.Invoke(session, reason);
    }

    internal static void RemoveSession(string id, Session session)
        => ((ICollection<KeyValuePair<string, Session>>)Sessions).Remove(new KeyValuePair<string, Session>(id, session));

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
        Cache<T>.HandleFunc = func;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void RegisterSync<T>(Action<Session, T> func)
    {
        Register<T>((session, message) => { func(session, message); return LuminTask.CompletedTask(); });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void RegisterRpc<TRequest, TResponse>(Func<Session, TRequest, TResponse, LuminTask> func)
    {
        Cache<TRequest, TResponse>.HandleFunc = func;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void RegisterSyncRpc<TRequest, TResponse>(Action<Session, TRequest, TResponse> func)
    {
        RegisterRpc<TRequest, TResponse>((session, request, response) => { func(session, request, response); return LuminTask.CompletedTask(); });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void RegisterDispatch(LuminNetDispatchHandler dispatch) => SessionDispatch = dispatch;

    public static async LuminTask Handle<T>(Session session, T message)
    {
        if (Cache<T>.HandleFunc == null) { _log?.LogWarning($"No handler for {typeof(T).FullName}"); return; }
        await Cache<T>.HandleFunc!(session, message);
    }

    public static async LuminTask Handle<TRequest, TResponse>(Session session, TRequest message, TResponse response)
    {
        if (Cache<TRequest, TResponse>.HandleFunc == null) { _log?.LogWarning($"No RPC handler for ({typeof(TRequest).FullName}, {typeof(TResponse).FullName})"); return; }
        await Cache<TRequest, TResponse>.HandleFunc!(session, message, response);
    }

    private static class Cache<T>
    {
        public static Func<Session, T, LuminTask>? HandleFunc;
    }

    private static class Cache<TRequest, TResponse>
    {
        public static Func<Session, TRequest, TResponse, LuminTask>? HandleFunc;
    }
}
