using System;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using LuminNet.Enum;
using LuminThread;

namespace LuminNet.Transport;

/// <summary>Adapts binary WebSocket fragments to the single-reader protocol stream.</summary>
public sealed class WebSocketStream : Stream
{
    private readonly WebSocket _ws;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private int _disposed;
    public WebSocketStream(WebSocket ws) => _ws = ws;

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

#if NET8_0_OR_GREATER
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))]
#endif
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (buffer.IsEmpty) return 0;
        while (true)
        {
            var result = await _ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return 0;
            if (result.MessageType != WebSocketMessageType.Binary) throw new InvalidDataException("Expected a binary WebSocket frame.");
            if (result.Count > 0) return result.Count;
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

#if NET8_0_OR_GREATER
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder))]
#endif
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try { await _ws.SendAsync(buffer, WebSocketMessageType.Binary, true, ct).ConfigureAwait(false); }
        finally { _writeLock.Release(); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0) _ws.Dispose();
        base.Dispose(disposing);
    }

    public override bool CanRead => _disposed == 0;
    public override bool CanWrite => _disposed == 0;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] b, int o, int c) => throw new NotSupportedException();
    public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
    public override long Seek(long o, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

public sealed class LuminNetWebSocketTransport : LuminNetChannel
{
    private WebSocketStream? _wsStream;
    private HttpListener?    _httpListener;
    private ClientWebSocket? _clientWs;
    private readonly CancellationTokenSource _cts = new();

    private bool _secure;

    protected internal override Stream Stream => _wsStream!;

    /// <summary>
    /// Use wss:// (TLS) for the CLIENT connection. Note: server-side wss with HttpListener
    /// requires an OS-level certificate binding (netsh http add sslcert) and an https://
    /// prefix; terminate TLS at a reverse proxy if that is impractical.
    /// </summary>
    public void UseSecure(bool secure = true) => _secure = secure;

    public override void Connect(string host, int port)
    {
        _clientWs = new ClientWebSocket();
        var scheme = _secure ? "wss" : "ws";
        _clientWs.ConnectAsync(new Uri($"{scheme}://{host}:{port}/"), CancellationToken.None)
                 .GetAwaiter().GetResult();
        _wsStream = new WebSocketStream(_clientWs);
    }

    public override async LuminTask ConnectAsync(string host, int port, CancellationToken ct = default)
    {
        _clientWs = new ClientWebSocket();
        var scheme = _secure ? "wss" : "ws";
        await _clientWs.ConnectAsync(new Uri($"{scheme}://{host}:{port}/"), ct).ConfigureAwait(false);
        _wsStream = new WebSocketStream(_clientWs);
    }

    public override void Listen(string host, int port)
    {
        var listenHost = host is "0.0.0.0" or "*" ? "+" : host;
        _httpListener  = new HttpListener();
        _httpListener.Prefixes.Add($"http://{listenHost}:{port}/");
        _httpListener.Start();
        LuminNetwork.Log($"[WebSocket] Listening on ws://{listenHost}:{port}/");
        AcceptLoopAsync(_cts.Token).Forget();
    }

    private async LuminTask AcceptLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var ctx = await _httpListener!.GetContextAsync();
                if (!ctx.Request.IsWebSocketRequest)
                {
                    ctx.Response.StatusCode = 400;
                    ctx.Response.Close();
                    continue;
                }
                HandleContextAsync(ctx).Forget();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (!ct.IsCancellationRequested)
            { LuminNetwork.LogError($"[WebSocket] AcceptLoop: {ex.Message}"); }
    }

    private async LuminTask HandleContextAsync(HttpListenerContext ctx)
    {
        try
        {
            var wsCtx     = await ctx.AcceptWebSocketAsync(null);
            var remoteEp  = ctx.Request.RemoteEndPoint;
            var transport = new LuminNetWebSocketTransport { Service = Service };
            var wsStream  = new WebSocketStream(wsCtx.WebSocket);
            transport._wsStream = wsStream;
            var session = Session.FromAcceptedWebSocket(transport, remoteEp);
            LuminNetwork.OnSessionConnected(session);
        }
        catch (Exception ex) { LuminNetwork.LogError($"[WebSocket] HandleContext: {ex.Message}"); }
    }

    public override void StartReceive(Session session)
        => FrameRouter.ReceiveAsync(session, _wsStream!, _cts.Token).Forget();

    public override void Disconnect()
    {
        _cts.Cancel();
        _wsStream?.Close();
        _httpListener?.Stop();

    }
}