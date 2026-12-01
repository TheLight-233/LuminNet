using LuminNet;
using LuminNet.Enum;
using LuminNet.Generated;

LuminNetwork.Listen(NetworkProtocol.Kcp, "127.0.0.1", 7777, RpcHandlers.All);
LuminNetwork.KeepAlive();
