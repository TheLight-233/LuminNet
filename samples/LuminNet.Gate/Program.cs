// See https://aka.ms/new-console-template for more information

using LuminNet;
using LuminNet.Attribute;
using LuminNet.Enum;
using LuminNet.Generated;
using LuminPack.Attribute;
using LuminThread;

LuminNetRuntime.Initialize();

LuminNetwork.Connect("Server", NetworkProtocol.Kcp, "127.0.0.1", 7777);

LuminNetwork.Listen(NetworkProtocol.Kcp, "127.0.0.1", 8080);

LuminNetwork.KeepAlive();

// Gate 需要定义和 Client 完全一致的消息类型+特性，
// 生成器才能为 DispatchForwardedRpc 生成转发 case。
// 协议类型位于 Samples.Shared，Client/Gate/Server 共享同一份定义。

namespace Samples.Gate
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
        public static void Handle(Session session, ref RequestStruct request, ref ResponseStruct response)
        {
            LuminNetwork.Log($"接收到了{request.ID}");
        }
    }
}
