using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using LuminNet.Enum;
using LuminThread;

namespace LuminNet.Transport;

/// <summary>
/// WebSocket receive stream backed by a lock-free Channel.
///
/// Channel&lt;(byte[], int)&gt; — the WebSocket pump writes completed message buffers;
/// ReadAsync drains them. No locks/semaphores on the hot receive path.
///
/// Write serialisation: WebSocket.SendAsync must not be called concurrently. A single
/// SemaphoreSlim(_writeLock) covers both business writes and ping frames — this is the
/// WebSocket equivalent of TCP's LockedStream.
/// </summary>
internal sealed class WebSocketStream : Stream
{
    private readonly WebSocket _ws;
    private volatile bool      _closed;

    private readonly Channel<(byte[] buf, int len)> _pipe =
        Channel.CreateBounded<(byte[], int)>(new BoundedChannelOptions(32)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode     = BoundedChannelFullMode.Wait,
        });

    private byte[] _activeBuf = Array.Empty<byte>();
    private int    _activeOff = 0;
    private int    _activeLen = 0;

    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private readonly CancellationTokenSource _cts = new();
    private int _disposed;

    internal Session?  OwnerSession;
    internal Action<Session, DisconnectReason>? OnDisconnect;

    public WebSocketStream(WebSocket ws)
    {
        _ws = ws;
        ReceiveLoopAsync(_cts.Token).Forget();
    }

    private async LuminTask ReceiveLoopAsync(CancellationToken ct)
    {
        var writer = _pipe.Writer;
        try
        {
            while (!ct.IsCancellationRequested && !_closed)
            {
                const int InitSize = 64 * 1024;
                var buf      = ArrayPool<byte>.Shared.Rent(InitSize);
                int totalLen = 0;
                bool handedOff = false;

                try
                {
                    WebSocketReceiveResult result;
                    do
                    {
                        if (totalLen >= buf.Length)
                        {
                            // Bound the accumulation buffer so a single ever-growing
                            // message can't be used to exhaust memory.
                            if (buf.Length >= LuminNetwork.MaxPayloadLength)
                                throw new InvalidDataException(
                                    $"[WebSocket] inbound message exceeds MaxPayloadLength {LuminNetwork.MaxPayloadLength}.");
                            int newSize = buf.Length * 2;
                            var bigger  = ArrayPool<byte>.Shared.Rent(newSize);
                            Buffer.BlockCopy(buf, 0, bigger, 0, totalLen);
                            ArrayPool<byte>.Shared.Return(buf);
                            buf = bigger;
                        }

                        result = await _ws.ReceiveAsync(
                            new ArraySegment<byte>(buf, totalLen, buf.Length - totalLen), ct);

                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            NotifyDisconnect(DisconnectReason.RemoteClose);
                            return;
                        }
                        totalLen += result.Count;
                    }
                    while (!result.EndOfMessage);

                    if (totalLen == 0) continue;

                    await writer.WriteAsync((buf, totalLen), ct).ConfigureAwait(false);
                    handedOff = true;
                }
                finally
                {
                    if (!handedOff)
                        ArrayPool<byte>.Shared.Return(buf);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { NotifyDisconnect(DisconnectReason.RemoteClose); }
        catch               { NotifyDisconnect(DisconnectReason.Error); }
        finally { writer.TryComplete(); }
    }

    private void NotifyDisconnect(DisconnectReason reason)
    {
        _closed = true;
        _pipe.Writer.TryComplete();
        if (OwnerSession != null && OnDisconnect != null)
            OnDisconnect(OwnerSession, reason);
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
    {
        while (true)
        {
            if (_activeLen > 0)
            {
                int copy = Math.Min(_activeLen, count);
                Buffer.BlockCopy(_activeBuf, _activeOff, buffer, offset, copy);
                _activeOff += copy;
                _activeLen -= copy;
                if (_activeLen == 0) ReturnActiveBuf();
                return copy;
            }

            if (_closed) throw new EndOfStreamException("WebSocket closed.");

            if (!await _pipe.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
                throw new EndOfStreamException("WebSocket closed.");

            if (_pipe.Reader.TryRead(out var item))
            {
                _activeBuf = item.buf;
                _activeOff = 0;
                _activeLen = item.len;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ReturnActiveBuf()
    {
        if (_activeBuf.Length > 0)
            ArrayPool<byte>.Shared.Return(_activeBuf);
        _activeBuf = Array.Empty<byte>();
        _activeOff = 0;
    }

    public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
    {
        if (_ws.State != WebSocketState.Open) return;
        await _writeLock.WaitAsync(ct);
        try
        {
            if (_ws.State != WebSocketState.Open) return;
            await _ws.SendAsync(new ArraySegment<byte>(buffer, offset, count),
                WebSocketMessageType.Binary, true, ct);
        }
        finally { _writeLock.Release(); }
    }

    public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;

    public override void Close()
    {
        if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0) return;
        _closed = true;
        _cts.Cancel();
        _pipe.Writer.TryComplete();
        ReturnActiveBuf();
        base.Close();
    }

    protected override void Dispose(bool disposing) { Close(); base.Dispose(disposing); }

    public override bool CanRead  => !_closed;
    public override bool CanWrite => !_closed;
    public override bool CanSeek  => false;
    public override long Length   => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int  Read (byte[] b, int o, int c) => throw new NotSupportedException("Use ReadAsync.");
    public override void Write(byte[] b, int o, int c) => throw new NotSupportedException("Use WriteAsync.");
    public override void Flush() { }
    public override long Seek(long o, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long v)               => throw new NotSupportedException();
}

public sealed class LuminNetWebSocketTransport : LuminNetChannel
{
    private WebSocketStream? _wsStream;
    private HttpListener?    _httpListener;
    private ClientWebSocket? _clientWs;
    private readonly CancellationTokenSource _cts = new();

    private bool _secure;

    private static readonly byte[] _pingFrame;
    private static readonly byte[] _pongFrame;

    // Funnels EVERY disconnect signal (frame loop, WS pump, remote close) through
    // Session.Disconnect so the socket is closed, pending RPCs are faulted, and the
    // OnDisconnected event fires exactly once (Session.Disconnect is idempotent).
    private static readonly Action<Session, DisconnectReason> _disconnectViaSession =
        static (s, r) => s.Disconnect(r);

    private const int MaxKeyInline = 256;

    static LuminNetWebSocketTransport()
    {
        _pingFrame = new byte[4];
        _pongFrame = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(_pingFrame, LuminNetOpCodes.Ping);
        BinaryPrimitives.WriteInt32LittleEndian(_pongFrame, LuminNetOpCodes.Pong);
    }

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
            var transport = new LuminNetWebSocketTransport();
            var wsStream  = new WebSocketStream(wsCtx.WebSocket);
            transport._wsStream = wsStream;
            var session = Session.FromAcceptedWebSocket(transport, remoteEp);
            wsStream.OwnerSession = session;
            wsStream.OnDisconnect = _disconnectViaSession;
            LuminNetwork.OnSessionConnected(session);
        }
        catch (Exception ex) { LuminNetwork.LogError($"[WebSocket] HandleContext: {ex.Message}"); }
    }

    public override void StartReceive(Session session)
    {
        if (_wsStream != null)
        {
            _wsStream.OwnerSession = session;
            _wsStream.OnDisconnect = _disconnectViaSession;
        }
        ReceiveLoopAsync(session, _cts.Token).Forget();
    }

    private async LuminTask ReceiveLoopAsync(Session session, CancellationToken ct)
    {
        var hdr    = new byte[4]; // owned by this coroutine
        var stream = _wsStream!;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                int op = await LuminNetFrameReader.ReadInt32Async(stream, hdr, ct);

                if (op == LuminNetOpCodes.Ping)
                {
                    await stream.WriteAsync(_pongFrame, 0, 4, ct);
                    session.UpdateLastPing();
                    continue;
                }

                if (op == LuminNetOpCodes.Pong) { session.UpdateLastPong(); continue; }

                if (op == LuminNetOpCodes.Forward)
                {
                    int keyLen = await LuminNetFrameReader.ReadInt32Async(stream, hdr, ct);
                    if (keyLen <= 0 || keyLen > LuminNetwork.MaxKeyLength)
                        throw new InvalidDataException($"[WebSocket] Forward: invalid keyLen={keyLen}");
                    bool rented = keyLen > MaxKeyInline;
                    var  keyBuf = rented ? ArrayPool<byte>.Shared.Rent(keyLen) : new byte[keyLen];
                    try
                    {
                        await LuminNetFrameReader.ReadExactAsync(stream, keyBuf, 0, keyLen, ct);
                        string key     = System.Text.Encoding.UTF8.GetString(keyBuf, 0, keyLen);
                        int    innerOp = await LuminNetFrameReader.ReadInt32Async(stream, hdr, ct);
                        var    target  = LuminNetwork.GetSession(key);
                        if (target != null && target.IsConnected)
                            await LuminNetFrameWriter.PipeMessageAsync(stream, target.Stream, innerOp, ct);
                        else
                        {
                            LuminNetwork.LogWarning($"[WebSocket] Forward: target '{key}' not found, skipping.");
                            await SkipPayloadAsync(stream, hdr, ct);
                        }
                    }
                    finally { if (rented) ArrayPool<byte>.Shared.Return(keyBuf); }
                    continue;
                }

                if (op == LuminNetOpCodes.ForwardRpc)
                {
                    int keyLen = await LuminNetFrameReader.ReadInt32Async(stream, hdr, ct);
                    if (keyLen <= 0 || keyLen > LuminNetwork.MaxKeyLength)
                        throw new InvalidDataException($"[WebSocket] ForwardRpc: invalid keyLen={keyLen}");
                    bool rented = keyLen > MaxKeyInline;
                    var  keyBuf = rented ? ArrayPool<byte>.Shared.Rent(keyLen) : new byte[keyLen];
                    try
                    {
                        await LuminNetFrameReader.ReadExactAsync(stream, keyBuf, 0, keyLen, ct);
                        string key         = System.Text.Encoding.UTF8.GetString(keyBuf, 0, keyLen);
                        int    innerOp     = await LuminNetFrameReader.ReadInt32Async(stream, hdr, ct);
                        int    clientRpcId = await LuminNetFrameReader.ReadInt32Async(stream, hdr, ct);
                        var    target      = LuminNetwork.GetSession(key);
                        if (target != null && target.IsConnected)
                        {
                            int plen = await LuminNetFrameReader.ReadLengthAsync(stream, hdr, ct);
                            // Own the bytes so the receive loop keeps draining while the
                            // backend round-trips (no head-of-line blocking per client).
                            var req = new byte[plen];
                            await LuminNetFrameReader.ReadExactAsync(stream, req, 0, plen, ct);
                            if (LuminNetwork.ForwardedRpcDispatch != null)
                                RunForwardedRpc(session, target, innerOp, clientRpcId, req, plen).Forget();
                            else
                                LuminNetwork.LogWarning($"[WebSocket] ForwardedRpcDispatch not registered, innerOp={innerOp}");
                        }
                        else
                        {
                            LuminNetwork.LogWarning($"[WebSocket] ForwardRpc: target '{key}' not found, skipping.");
                            await SkipPayloadAsync(stream, hdr, ct);
                        }
                    }
                    finally { if (rented) ArrayPool<byte>.Shared.Return(keyBuf); }
                    continue;
                }

                if (LuminNetwork.SessionDispatch != null)
                    await LuminNetwork.SessionDispatch(session, op, stream);
                else
                    LuminNetwork.LogWarning($"[WebSocket] SessionDispatch not registered, opCode={op}");
            }
        }
        catch (OperationCanceledException) { }
        catch (EndOfStreamException)       { session.Disconnect(DisconnectReason.RemoteClose); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LuminNetwork.LogError($"[WebSocket] ReceiveLoop: {ex}");
            session.Disconnect(DisconnectReason.Error);
        }
    }

    private static async LuminTask RunForwardedRpc(
        Session client, Session target, int innerOp, int clientRpcId, byte[] req, int len)
    {
        try { await LuminNetwork.ForwardedRpcDispatch!(client, target, innerOp, clientRpcId, req, len); }
        catch (Exception ex) { LuminNetwork.LogError($"[WebSocket] ForwardedRpc dispatch failed: {ex.Message}"); }
    }

    private static async LuminTask SkipPayloadAsync(Stream stream, byte[] hdr, CancellationToken ct)
    {
        int skip = await LuminNetFrameReader.ReadLengthAsync(stream, hdr, ct);
        var buf  = ArrayPool<byte>.Shared.Rent(skip);
        try { await LuminNetFrameReader.ReadExactAsync(stream, buf, 0, skip, ct); }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }

    internal async LuminTask SendPingAsync(CancellationToken ct)
    {
        if (_wsStream == null) return;
        await _wsStream.WriteAsync(_pingFrame, 0, 4, ct);
    }

    public override void Disconnect()
    {
        _cts.Cancel();
        _wsStream?.Close();
        _httpListener?.Stop();
        _clientWs?.Abort();
    }
}
