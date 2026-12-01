using LuminNet;
using LuminNet.Enum;

LuminNetwork.AuthorizeForwarding = (_, route) => string.Equals(route, "Server", StringComparison.Ordinal);
LuminNetwork.Connect("Server", NetworkProtocol.Kcp, "127.0.0.1", 7777);
LuminNetwork.Listen(NetworkProtocol.Kcp, "127.0.0.1", 8080);
LuminNetwork.KeepAlive();
