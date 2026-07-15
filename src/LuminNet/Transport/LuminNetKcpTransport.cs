using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using LuminKcp.Core;
using LuminNet.Enum;
using LuminPack.Utility;
using LuminThread;

namespace LuminNet.Transport;

/// <summary>
/// Stream adapter over KcpSession.
///   KcpSession.ReceiveAsync ──► Channel&lt;(byte[], int)&gt; ──► ReadAsync callers
///
/// KcpSession.Send is NOT thread-safe and, in stream mode, concurrent Send calls
/// could interleave bytes of different frames. All Send calls (business writes and
/// heartbeat pings) are therefore serialized by an internal lock — this is the KCP
/// equivalent of TCP's LockedStream. (KcpSession owns its own Input/Update/Receive
/// synchronization via its update loop.)
/// </summary>
public sealed class KcpStream : Stream
{
    private readonly KcpSession _kcp;
    private readonly object     _sendLock = new();
    private volatile bool       _closed;

    private readonly Channel<(byte[] buf, int len)> _pipe =
        Channel.CreateBounded<(byte[], int)>(new BoundedChannelOptions(32)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode     = BoundedChannelFullMode.Wait,
        });

    private byte[] _activeBuf  = Array.Empty<byte>();
    private int    _activeOff  = 0;
    private int    _activeLen  = 0;

    private int _disposed;

    public KcpStream(KcpSession kcp)
    {
        _kcp = kcp;
        ReceiveLoopAsync().Forget();
    }

    private async LuminTask ReceiveLoopAsync()
    {
        const int BufSize = 4096;
        var writer = _pipe.Writer;

        while (!_closed)
        {
            var buf = ArrayPool<byte>.Shared.Rent(BufSize);
            int n;
            try
            {
                n = await _kcp.ReceiveAsync(buf).ConfigureAwait(false);
            }
            catch
            {
                ArrayPool<byte>.Shared.Return(buf);
                break;
            }

            if (n <= 0)
            {
                ArrayPool<byte>.Shared.Return(buf);
                if (_kcp.IsDisconnected) { _closed = true; break; }
                continue;
            }

            if (_disposed != 0) { ArrayPool<byte>.Shared.Return(buf); break; }

            try
            {
                await writer.WriteAsync((buf, n)).ConfigureAwait(false);
            }
            catch
            {
                ArrayPool<byte>.Shared.Return(buf);
                break;
            }
        }

        writer.TryComplete();
    }

    public bool IsClosed => _closed;

    public override bool CanRead  => !_closed;
    public override bool CanWrite => !_closed;
    public override bool CanSeek  => false;
    public override long Length   => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long o, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long v)               => throw new NotSupportedException();
    public override int  Read(byte[] b, int o, int c)    => throw new NotSupportedException("Use ReadAsync.");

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

            if (_closed) return 0;

            if (!await _pipe.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
                return 0;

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

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
    {
        if (_closed) return Task.CompletedTask;
        lock (_sendLock) { _kcp.Send(buffer.AsSpan(offset, count)); }
        return Task.CompletedTask;
    }

    public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
    public override void Flush() { }

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (_closed) return;
        lock (_sendLock) { _kcp.Send(buffer.AsSpan(offset, count)); }
    }

    public override void Close()
    {
        if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0) return;
        _closed = true;
        _pipe.Writer.TryComplete();
        ReturnActiveBuf();
        base.Close();
    }

    protected override void Dispose(bool disposing) { Close(); base.Dispose(disposing); }
}

internal static class KcpUdpReceiver
{
    internal static void Start(Socket socket, ConcurrentDictionary<uint, KcpSession> convMap, CancellationToken ct)
        => ReceiveLoopAsync(socket, convMap, ct).Forget();

    private static async LuminTask ReceiveLoopAsync(
        Socket socket, ConcurrentDictionary<uint, KcpSession> convMap, CancellationToken ct)
    {
        byte[]   buf = ArrayPool<byte>.Shared.Rent(65536);
        EndPoint ep  = new IPEndPoint(IPAddress.Any, 0);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n;
                try
                {
#if NET5_0_OR_GREATER
                    var result = await socket
                        .ReceiveFromAsync(buf.AsMemory(0, buf.Length), SocketFlags.None, ep, ct)
                        .ConfigureAwait(false);
                    n  = result.ReceivedBytes;
                    ep = result.RemoteEndPoint;
#else
                    n = await LuminTask.Run(() =>
                    {
                        EndPoint localEp = new IPEndPoint(IPAddress.Any, 0);
                        int recv = socket.ReceiveFrom(buf, 0, buf.Length, SocketFlags.None, ref localEp);
                        ep = localEp;
                        return recv;
                    }, false);
#endif
                }
                catch (SocketException) when (ct.IsCancellationRequested) { break; }
                catch (SocketException ex)
                {
                    if (ct.IsCancellationRequested) break;
                    if (ex.SocketErrorCode == SocketError.ConnectionReset)
                    {
                        if (buf.Length >= 4)
                        {
                            uint deadConv = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(0, 4));
                            if (deadConv != 0 && convMap.TryRemove(deadConv, out var dead))
                                dead.Dispose();
                        }
                        continue;
                    }
                    LuminNetwork.LogError($"[KCP] UdpReceiver: {ex.SocketErrorCode}");
                    break;
                }

                if (n < KcpProtocol.IKCP_OVERHEAD) continue;
                uint c = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(0, 4));
                if (convMap.TryGetValue(c, out var session))
                    session.Input(buf.AsSpan(0, n));
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }
}

public sealed class LuminNetKcpTransport : LuminNetChannel
{
    private KcpSession? _kcpSession;
    private KcpStream?  _kcpStream;
    private Socket?     _udpSocket;
    private readonly CancellationTokenSource _cts = new();

    private bool _sharedSocket;
    private ConcurrentDictionary<uint, KcpSession>? _clientConvMap;

    // Server-child bookkeeping for eviction + source validation.
    private ConcurrentDictionary<uint, LuminNetKcpTransport>? _convMap;
    private uint        _conv;
    private IPEndPoint? _remoteEp;

    private int _disposed;

    private static readonly byte[] _pingFrame;
    private static readonly byte[] _pongFrame;

    private const int MaxKeyInline = 256;

    static LuminNetKcpTransport()
    {
        _pingFrame = new byte[4];
        _pongFrame = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(_pingFrame, LuminNetOpCodes.Ping);
        BinaryPrimitives.WriteInt32LittleEndian(_pongFrame, LuminNetOpCodes.Pong);
    }

    public LuminNetKcpTransport() { }

    protected internal override Stream Stream => _kcpStream!;
    protected internal override IPEndPoint? RemoteEndPoint => _remoteEp;

    public override void Connect(string host, int port)
    {
        var remoteEp = ResolveEndPoint(host, port);
        _remoteEp    = remoteEp;
        _udpSocket   = CreateUdpSocket();
        _udpSocket.Bind(new IPEndPoint(IPAddress.Any, 0));

        uint conv   = GenerateConvId();
        var  pool   = new SegmentPool(128, 1500);
        _kcpSession = new KcpSession(conv, _udpSocket, remoteEp, pool);
        ApplyFastMode(_kcpSession);
        _kcpSession.Start();
        _kcpStream = new KcpStream(_kcpSession);

        _clientConvMap = new ConcurrentDictionary<uint, KcpSession>();
        _clientConvMap[conv] = _kcpSession;
        KcpUdpReceiver.Start(_udpSocket, _clientConvMap, _cts.Token);
    }

    public override async LuminTask ConnectAsync(string host, int port, CancellationToken ct = default)
        => await LuminTask.Run(() => Connect(host, port), false);

    public override void Listen(string host, int port)
    {
        var address = ResolveBindAddress(host);
        _udpSocket  = CreateUdpSocket();
        _udpSocket.Bind(new IPEndPoint(address, port));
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

    private static IPEndPoint ResolveEndPoint(string host, int port)
    {
        if (IPAddress.TryParse(host, out var ip)) return new IPEndPoint(ip, port);
        var addrs = Dns.GetHostAddresses(host);
        foreach (var a in addrs)
            if (a.AddressFamily == AddressFamily.InterNetwork) return new IPEndPoint(a, port);
        if (addrs.Length > 0) return new IPEndPoint(addrs[0], port);
        throw new SocketException((int)SocketError.HostNotFound);
    }

    private async LuminTask AcceptLoopAsync(CancellationToken ct)
    {
        LuminNetwork.Log($"[KCP] Listening on {_udpSocket!.LocalEndPoint}");

        byte[]   recvBuf  = ArrayPool<byte>.Shared.Rent(65536);
        var      convMap  = new ConcurrentDictionary<uint, LuminNetKcpTransport>();
        EndPoint remoteEp = new IPEndPoint(IPAddress.Any, 0);
        int      dropCount = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                int received = 0;
                try
                {
#if NET5_0_OR_GREATER
                    var result = await _udpSocket!
                        .ReceiveFromAsync(recvBuf.AsMemory(0, recvBuf.Length), SocketFlags.None, remoteEp, ct)
                        .ConfigureAwait(false);
                    received = result.ReceivedBytes;
                    remoteEp = result.RemoteEndPoint;
#else
                    received = _udpSocket!.ReceiveFrom(recvBuf, 0, recvBuf.Length, SocketFlags.None, ref remoteEp);
#endif
                }
                catch (SocketException) when (ct.IsCancellationRequested) { break; }
                catch (SocketException ex)
                {
                    if (ct.IsCancellationRequested) break;
                    if (ex.SocketErrorCode == SocketError.ConnectionReset)
                    {
                        uint deadConv = received >= 0 && recvBuf.Length >= 4
                            ? BinaryPrimitives.ReadUInt32LittleEndian(recvBuf.AsSpan(0, 4)) : 0;
                        if (deadConv != 0 && convMap.TryGetValue(deadConv, out var deadChild))
                            deadChild.Disconnect();
                        continue;
                    }
                    LuminNetwork.LogError($"[KCP] AcceptLoop: {ex.SocketErrorCode}");
                    continue;
                }

                if (received < KcpProtocol.IKCP_OVERHEAD) continue;

                uint conv = BinaryPrimitives.ReadUInt32LittleEndian(recvBuf.AsSpan(0, 4));

                if (convMap.TryGetValue(conv, out var child))
                {
                    // Off-path injection defence: a packet claiming an existing conv must
                    // come from the same source IP that established it. (Same-IP port
                    // rebind still feeds input; full NAT-rebind handling and protection
                    // against on-path attackers requires a cryptographic handshake/DTLS —
                    // see CHANGES.md.)
                    if (LuminNetwork.KcpValidateSourceAddress &&
                        remoteEp is IPEndPoint src && child._remoteEp is { } bound &&
                        !src.Address.Equals(bound.Address))
                    {
                        if ((++dropCount & 0x3FF) == 1)
                            LuminNetwork.LogWarning(
                                $"[KCP] dropped {dropCount} packet(s) with mismatched source for conv={conv} " +
                                $"(latest {src.Address}, expected {bound.Address}).");
                        continue;
                    }
                    child._kcpSession!.Input(recvBuf.AsSpan(0, received));
                }
                else
                {
                    // New conversation: enforce the cap to bound memory under UDP flooding.
                    if (convMap.Count >= LuminNetwork.MaxKcpSessions)
                    {
                        if ((++dropCount & 0x3FF) == 1)
                            LuminNetwork.LogWarning(
                                $"[KCP] session cap {LuminNetwork.MaxKcpSessions} reached; dropping new conv={conv}.");
                        continue;
                    }

                    var ep      = CloneEndPoint(remoteEp);
                    var pool    = new SegmentPool(128, 1500);
                    var session = new KcpSession(conv, _udpSocket!, ep, pool);
                    ApplyFastMode(session);
                    session.Start();

                    child = new LuminNetKcpTransport
                    {
                        _kcpSession   = session,
                        _kcpStream    = new KcpStream(session),
                        _udpSocket    = _udpSocket,
                        _sharedSocket = true,
                        _conv         = conv,
                        _convMap      = convMap,
                        _remoteEp     = ep as IPEndPoint,
                    };

                    convMap[conv] = child;
                    session.Input(recvBuf.AsSpan(0, received));

                    var luminSession = Session.FromAcceptedKcp(child,
                        ep as IPEndPoint ?? new IPEndPoint(IPAddress.None, 0));
                    LuminNetwork.OnSessionConnected(luminSession);
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            ArrayPool<byte>.Shared.Return(recvBuf);
            foreach (var child in convMap.Values)
                child.Disconnect();
        }
    }

    public override void StartReceive(Session session)
        => ReceiveLoopAsync(session, _cts.Token).Forget();

    private async LuminTask ReceiveLoopAsync(Session session, CancellationToken ct)
    {
        var hdr    = new byte[4]; // owned exclusively by this coroutine
        var stream = _kcpStream!;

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
                        throw new InvalidDataException($"[KCP] Forward: invalid keyLen={keyLen}");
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
                            LuminNetwork.LogWarning($"[KCP] Forward: target '{key}' not found, skipping.");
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
                        throw new InvalidDataException($"[KCP] ForwardRpc: invalid keyLen={keyLen}");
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
                            var req  = new byte[plen];
                            await LuminNetFrameReader.ReadExactAsync(stream, req, 0, plen, ct);
                            if (LuminNetwork.ForwardedRpcDispatch != null)
                                RunForwardedRpc(session, target, innerOp, clientRpcId, req, plen).Forget();
                            else
                                LuminNetwork.LogWarning($"[KCP] ForwardedRpcDispatch not registered, innerOp={innerOp}");
                        }
                        else
                        {
                            LuminNetwork.LogWarning($"[KCP] ForwardRpc: target '{key}' not found, skipping.");
                            await SkipPayloadAsync(stream, hdr, ct);
                        }
                    }
                    finally { if (rented) ArrayPool<byte>.Shared.Return(keyBuf); }
                    continue;
                }

                if (LuminNetwork.SessionDispatch != null)
                    await LuminNetwork.SessionDispatch(session, op, stream);
                else
                    LuminNetwork.LogWarning($"[KCP] SessionDispatch not registered, opCode={op}");
            }
        }
        catch (OperationCanceledException) { }
        catch (EndOfStreamException)       { session.Disconnect(DisconnectReason.RemoteClose); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LuminNetwork.LogError($"[KCP] ReceiveLoop: {ex}");
            session.Disconnect(DisconnectReason.Error);
        }
    }

    private static async LuminTask RunForwardedRpc(
        Session client, Session target, int innerOp, int clientRpcId, byte[] req, int len)
    {
        try { await LuminNetwork.ForwardedRpcDispatch!(client, target, innerOp, clientRpcId, req, len); }
        catch (Exception ex) { LuminNetwork.LogError($"[KCP] ForwardedRpc dispatch failed: {ex.Message}"); }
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
        if (_kcpStream == null || _kcpStream.IsClosed) return;
        await _kcpStream.WriteAsync(_pingFrame, 0, 4, ct);
    }

    public override void Disconnect()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { /* ignore */ }
        _convMap?.TryRemove(_conv, out _);
        _kcpStream?.Close();
        _kcpSession?.Stop();
        _kcpSession?.Dispose();
        if (!_sharedSocket) _udpSocket?.Close();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Socket CreateUdpSocket()
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress,    true);
        s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.SendBuffer,    4 * 1024 * 1024);
        s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReceiveBuffer, 4 * 1024 * 1024);
        return s;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ApplyFastMode(KcpSession s)
    {
        s.SetNoDelay(1, 10, 2, 1);
        s.SetWndSize(256, 256);
        s.SetMtu(1200);
        s.SetStreamMode(true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint GenerateConvId()
    {
#if NET6_0_OR_GREATER
        return (uint)Random.Shared.Next(1, int.MaxValue);
#else
        return (uint)new Random().Next(1, int.MaxValue);
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static EndPoint CloneEndPoint(EndPoint ep)
        => ep is IPEndPoint ip ? new IPEndPoint(ip.Address, ip.Port) : ep;
}
