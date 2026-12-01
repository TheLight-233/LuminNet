using System;
using LuminNet;
using LuminNet.Enum;
using Samples.Protocols;

using var session = await LuminNetwork.ConnectAsync(NetworkProtocol.Kcp, "127.0.0.1", 8080);
await session.SendRequest(322);
var response = await session.RequestAsync(1000);
Console.WriteLine(response.ID);

var request = new Request { ID = 7 };
await session.Send(request);
response = await session.SendRpc(request);
Console.WriteLine(response.ID);
