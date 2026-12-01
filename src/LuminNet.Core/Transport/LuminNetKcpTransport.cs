using System;
using System.Buffers;

using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using LuminKcp.Core;
using LuminNet.Enum;
using LuminThread;

namespace LuminNet.Transport;

internal static class KcpUdpReceiver
{
    internal static void Start(Socket socket, uint conv, IPEndPoint peer, KcpStream stream, CancellationToken ct)
        => ReceiveLoopAsync(socket, conv, peer, stream, ct).Forget();

    private static async LuminTask ReceiveLoopAsync(
        Socket socket, uint conv, IPEndPoint peer, KcpStream stream, CancellationToken ct)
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
                    var result = await socket.ReceiveFromAsync(new ArraySegment<byte>(buf), SocketFlags.None, ep).ConfigureAwait(false);
                    n = result.ReceivedBytes;
                    ep = result.RemoteEndPoint;
#endif
                }
                catch (SocketException) when (ct.IsCancellationRequested) { break; }
                catch (SocketException ex)
                {
                    if (ct.IsCancellationRequested) break;
                    if (ex.SocketErrorCode == SocketError.ConnectionReset) break;
                    LuminNetwork.LogError($"[KCP] UdpReceiver: {ex.SocketErrorCode}");
                    break;
                }

                if (n < KcpProtocol.IKCP_OVERHEAD) continue;
                uint c = WireScalar.Read<uint>(buf.AsSpan(0, 4));
                if (c == conv && peer.Equals(ep))
                    stream.Input(buf.AsSpan(0, n));
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        finally { ArrayPool<byte>.Shared.Return(buf); stream.Dispose(); }
    }
}

public sealed class LuminNetKcpTransport : LuminNetChannel
{
    private KcpStream?  _kcpStream;
    private Socket?     _udpSocket;
    private readonly CancellationTokenSource _cts = new();

    private bool _sharedSocket;

    // Server-child bookkeeping for eviction + source validation.
    private ConcurrentDictionary<uint, LuminNetKcpTransport>? _convMap;
    private uint        _conv;
    private IPEndPoint? _remoteEp;

    private int _disposed;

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
        _kcpStream = new KcpStream(conv, _udpSocket, remoteEp);
        KcpUdpReceiver.Start(_udpSocket, conv, remoteEp, _kcpStream, _cts.Token);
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
                    var result = await _udpSocket!.ReceiveFromAsync(new ArraySegment<byte>(recvBuf), SocketFlags.None, remoteEp).ConfigureAwait(false);
                    received = result.ReceivedBytes;
                    remoteEp = result.RemoteEndPoint;
#endif
                }
                catch (SocketException) when (ct.IsCancellationRequested) { break; }
                catch (SocketException ex)
                {
                    if (ct.IsCancellationRequested) break;
                    if (ex.SocketErrorCode == SocketError.ConnectionReset) continue;
                    LuminNetwork.LogError($"[KCP] AcceptLoop: {ex.SocketErrorCode}");
                    continue;
                }

                if (received < KcpProtocol.IKCP_OVERHEAD) continue;

                uint conv = WireScalar.Read<uint>(recvBuf.AsSpan(0, 4));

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
                    child._kcpStream!.Input(recvBuf.AsSpan(0, received));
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

                    child = new LuminNetKcpTransport
                    {
                        _kcpStream    = new KcpStream(conv, _udpSocket!, ep),
                        _udpSocket    = _udpSocket,
                        Service       = Service,
                        _sharedSocket = true,
                        _conv         = conv,
                        _convMap      = convMap,
                        _remoteEp     = ep as IPEndPoint,
                    };

                    convMap[conv] = child;
                    child._kcpStream!.Input(recvBuf.AsSpan(0, received));

                    var luminSession = Session.FromAcceptedKcp(child,
                        ep as IPEndPoint ?? new IPEndPoint(IPAddress.None, 0));
                    LuminNetwork.OnSessionConnected(luminSession);
                }
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        finally
        {
            ArrayPool<byte>.Shared.Return(recvBuf);
            foreach (var child in convMap.Values)
                child.Disconnect();
        }
    }

    public override void StartReceive(Session session)
        => FrameRouter.ReceiveAsync(session, _kcpStream!, _cts.Token).Forget();

    public override void Disconnect()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { /* ignore */ }
        _convMap?.TryRemove(_conv, out _);
        _kcpStream?.Close();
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
