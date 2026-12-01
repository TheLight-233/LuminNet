using LuminNet;
using LuminNet.Attribute;
using LuminNet.Generated;
using LuminPack.Attribute;
using LuminThread;

public static class StandardApi
{
    public static void Initialize() => LuminNetRuntime.Initialize();
    public static LuminTask Send(Session session) => session.SendStandardMessage(new StandardMessage { Value = 42 });
    public static LuminTask Notify(Session session, StandardSum value) => session.Send(in value);
    public static LuminTask<int> Sum(Session session, StandardSum value) => session.SendRpc(in value);

    [LuminProtocol(typeof(StandardMessage))]
    public static void Receive(Session session, StandardMessage message) { }
}

[LuminPackable, LuminNetMessage]
public partial struct StandardMessage { public int Value; }

public interface IStandardClock : IRpcService
{
    long Sample();
}

public struct StandardSum : IMessage, IRpc<int> { public int Left; public int Right; }

public static class StandardSumHandler
{
    public static void Handle(in StandardSum request, ref int result) => result = request.Left + request.Right;
}
