// See https://aka.ms/new-console-template for more information

using System;
using LuminNet;
using LuminNet.Enum;
using LuminNet.Generated;
using LuminNet.Log;
using LuminTask = LuminThread.LuminTask;
using Samples.Client;

LuminNetRuntime.Initialize();

var session = await LuminNetwork.ConnectAsync("Gate", NetworkProtocol.Kcp, "127.0.0.1", 8080);
var res = await session.SendRequestStructForResponseStruct(new RequestStruct()
{
    ID = 1000
});
LuminNetwork.Log($"response: {res.ID}");
await LuminTask.Delay(1000);
await session.SendRequest(322);
await LuminTask.Delay(1000);
await session.SendRequest(666);

Console.ReadLine();

session.Disconnect();
