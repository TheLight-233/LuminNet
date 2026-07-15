// See https://aka.ms/new-console-template for more information

using LuminNet;
using LuminNet.Attribute;
using LuminNet.Enum;
using LuminNet.Generated;
using LuminNet.Log;
using LuminThread;

LuminNetRuntime.Initialize();

LuminNetwork.Listen(NetworkProtocol.Kcp, "127.0.0.1", 7777);

Console.ReadLine();

namespace Samples.Server
{
    public static class ProtocolHandlers
    {
        [LuminProtocol(typeof(Request), typeof(Response))]
        public static async LuminTask Handle(Session session, Request request, Response response)
        {
            LuminNetwork.Log($"接收到了{request.ID}");
            response.ID = request.ID + 1000;
            await LuminTask.CompletedTask();
        }

        [LuminProtocol(typeof(Request))]
        public static async LuminTask Handle(Session session, Request request)
        {
            LuminNetwork.Log($"接收到了{request.ID}");
            await LuminTask.CompletedTask();
        }

        [LuminProtocol(typeof(RequestStruct), typeof(ResponseStruct))]
        public static void Handle(ref Session session, ref RequestStruct request, ref ResponseStruct response)
        {
            LuminNetwork.Log($"接收到了{request.ID}");
            response.ID = request.ID + 6666;
        }
    }
}
