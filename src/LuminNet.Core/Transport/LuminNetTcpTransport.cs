using System;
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
                var session = Session.FromAccepted(client, _serverCert, Service);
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

        await FrameRouter.ReceiveAsync(session, _stream!, ct);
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
