using LuminNet;
using LuminNet.Attribute;
using LuminThread;
using LuminPack.Attribute;
using Samples.Legacy;

[assembly: LuminPackable(typeof(Response))]

namespace Samples.Client;

public static class ProtocolHandlers
{
    [LuminProtocol(typeof(Request))]
    public static async LuminTask Handle(Session session, Request request)
    {
        await LuminTask.CompletedTask();
    }

    [LuminProtocol(typeof(Request), typeof(Response))]
    public static async LuminTask Handle(Session session, Request request, Response response)
    {
        await LuminTask.CompletedTask();
    }
}
