using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using LuminNet.Enum;
using LuminThread;

namespace LuminNet.Transport;

public sealed class LuminNetTcpTransport : LuminNetChannel
{
    private TcpClient?    _tcpClient;
    private Stream?       _rawStream;   // underlying NetworkStream (pre-TLS)
    private LockedStream? _stream;      // write-serialized stream handed to the rest of the stack
    private TcpListener?  _listener;
    private readonly CancellationTokenSource _cts = new();
    private int _disposed;

    private X509Certificate2? _serverCert;

    private static readonly byte[] _pingFrame;
    private static readonly byte[] _pongFrame;

    private const int MaxKeyInline = 256;

    static LuminNetTcpTransport()
    {
        _pingFrame = new byte[4];
        _pongFrame = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(_pingFrame, LuminNetOpCodes.Ping);
        BinaryPrimitives.WriteInt32LittleEndian(_pongFrame, LuminNetOpCodes.Pong);
    }

    protected internal override Stream Stream => _stream!;
    protected internal override IPEndPoint? RemoteEndPoint => _tcpClient?.Client.RemoteEndPoint as IPEndPoint;

    public void EnableTls(X509Certificate2 serverCertificate) => _serverCert = serverCertificate;

    internal static LuminNetTcpTransport FromAccepted(TcpClient client, X509Certificate2? cert = null)
    {
        var t          = new LuminNetTcpTransport();
        t._tcpClient   = client;
        t._serverCert  = cert;
        client.NoDelay = true;
        t._rawStream   = client.GetStream();
        // Non-TLS: stream is usable immediately. TLS: _stream is set after the
        // server handshake completes inside ReceiveLoopAsync.
        if (cert == null) t._stream = new LockedStream(t._rawStream);
        return t;
    }

    public override void Connect(string host, int port)
    {
        _tcpClient = new TcpClient { NoDelay = true };
        _tcpClient.Connect(host, port);
        _stream    = new LockedStream(_tcpClient.GetStream());
    }

    public override async LuminTask ConnectAsync(string host, int port, CancellationToken ct = default)
    {
        _tcpClient = new TcpClient { NoDelay = true };
#if NET5_0_OR_GREATER
        await _tcpClient.ConnectAsync(host, port, ct);
#else
        await _tcpClient.ConnectAsync(host, port);
#endif
        Stream netStream = _tcpClient.GetStream();
        if (_serverCert != null)
        {
            var ssl = new SslStream(netStream, false);
            await ssl.AuthenticateAsClientAsync(host);
            _stream = new LockedStream(ssl);
        }
        else _stream = new LockedStream(netStream);
    }

    public override void Listen(string host, int port)
    {
        var address = ResolveBindAddress(host);
        _listener   = new TcpListener(address, port);
        _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Start();
        AcceptLoopAsync(_cts.Token).Forget();
    }

    private static IPAddress ResolveBindAddress(string host)
    {
        if (host is "0.0.0.0" or "*") return IPAddress.Any;
        if (IPAddress.TryParse(host, out var ip)) return ip;
        var addrs = Dns.GetHostAddresses(host);
        foreach (var a in addrs)
            if (a.AddressFamily == AddressFamily.InterNetwork) return a;
        return addrs.Length > 0 ? addrs[0] : IPAddress.Any;
    }

    private async LuminTask AcceptLoopAsync(CancellationToken ct)
    {
        LuminNetwork.Log($"[TCP] Listening on {_listener!.LocalEndpoint}");
        try
        {
            while (!ct.IsCancellationRequested)
            {
#if NET5_0_OR_GREATER
                var client = await _listener.AcceptTcpClientAsync(ct);
#else
                var client = await _listener.AcceptTcpClientAsync();
                if (ct.IsCancellationRequested) { client.Close(); break; }
#endif
                var session = Session.FromAccepted(client, _serverCert);
                LuminNetwork.OnSessionConnected(session);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (!ct.IsCancellationRequested) { LuminNetwork.LogError($"[TCP] AcceptLoop: {ex.Message}"); }
    }

    public override void StartReceive(Session session) => ReceiveLoopAsync(session, _cts.Token).Forget();

    private async LuminTask ReceiveLoopAsync(Session session, CancellationToken ct)
    {
        // Server-side TLS upgrade (deferred from FromAccepted so the handshake runs async).
        if (_serverCert != null && _stream == null && _rawStream != null)
        {
            var ssl = new SslStream(_rawStream, false);
            try { await ssl.AuthenticateAsServerAsync(_serverCert); }
            catch (Exception ex)
            {
                LuminNetwork.LogError($"[TCP] TLS handshake failed: {ex.Message}");
                session.Disconnect(DisconnectReason.Error);
                return;
            }
            _stream = new LockedStream(ssl);
        }

        // hdr is owned exclusively by this coroutine for its whole lifetime,
        // so it is safe across await points (continuations may resume on any thread).
        var hdr    = new byte[4];
        var stream = _stream!;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int op = await LuminNetFrameReader.ReadInt32Async(stream, hdr, ct);

                if (op == LuminNetOpCodes.Ping)
                {
                    await stream.WriteAsync(_pongFrame, 0, 4, ct);
                    await stream.FlushAsync(ct);
                    session.UpdateLastPing();
                    continue;
                }
                if (op == LuminNetOpCodes.Pong) { session.UpdateLastPong(); continue; }

                if (op == LuminNetOpCodes.Forward)
                {
                    int keyLen = await LuminNetFrameReader.ReadInt32Async(stream, hdr, ct);
                    if (keyLen <= 0 || keyLen > LuminNetwork.MaxKeyLength)
                        throw new InvalidDataException($"[TCP] Forward: invalid keyLen={keyLen}");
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
                            LuminNetwork.LogWarning($"[TCP] Forward: target '{key}' not found, skipping.");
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
                        throw new InvalidDataException($"[TCP] ForwardRpc: invalid keyLen={keyLen}");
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
                            // Own the request bytes so the receive loop can keep reading while the
                            // forwarded RPC round-trips to the backend (no head-of-line blocking).
                            var req = ArrayPool<byte>.Shared.Rent(plen);
                            try
                            {
                                await LuminNetFrameReader.ReadExactAsync(stream, req, 0, plen, ct);
                                if (LuminNetwork.ForwardedRpcDispatch != null)
                                    RunForwardedRpc(session, target, innerOp, clientRpcId, req, plen).Forget();
                                else
                                    LuminNetwork.LogWarning(
                                        $"[TCP] ForwardedRpcDispatch not registered, innerOp={innerOp}");
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(req);
                            }
                            
                        }
                        else
                        {
                            LuminNetwork.LogWarning($"[TCP] ForwardRpc: target '{key}' not found, skipping.");
                            await SkipPayloadAsync(stream, hdr, ct);
                        }
                    }
                    finally { if (rented) ArrayPool<byte>.Shared.Return(keyBuf); }
                    continue;
                }

                if (LuminNetwork.SessionDispatch != null)
                    await LuminNetwork.SessionDispatch(session, op, stream);
                else
                    LuminNetwork.LogWarning($"[TCP] SessionDispatch not registered, opCode={op}");
            }
        }
        catch (OperationCanceledException) { }
        catch (EndOfStreamException) { session.Disconnect(DisconnectReason.RemoteClose); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LuminNetwork.LogError($"[TCP] ReceiveLoop: {ex}");
            session.Disconnect(DisconnectReason.Error);
        }
    }

    private static async LuminTask RunForwardedRpc(
        Session client, Session target, int innerOp, int clientRpcId, byte[] req, int len)
    {
        try { await LuminNetwork.ForwardedRpcDispatch!(client, target, innerOp, clientRpcId, req, len); }
        catch (Exception ex) { LuminNetwork.LogError($"[TCP] ForwardedRpc dispatch failed: {ex.Message}"); }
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
        var s = _stream;
        if (s == null) return;
        await s.WriteAsync(_pingFrame, 0, 4, ct);
        await s.FlushAsync(ct);
    }

    public override void Disconnect()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { /* ignore */ }
        _listener?.Stop();
        _stream?.Close();
        _rawStream = null;
        _tcpClient?.Close();
    }
}
