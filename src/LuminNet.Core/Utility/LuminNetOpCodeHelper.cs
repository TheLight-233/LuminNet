using LuminNet.Protocol;

namespace LuminNet.Utility;

public static class LuminNetOpCodeHelper
{
    private static class Codes<T>
    {
        internal static readonly int Message = ProtocolHash.Message(typeof(T).Name);
        internal static readonly int Response = ProtocolHash.Response(typeof(T).Name);
    }

    private static class Pair<TRequest, TResponse>
    {
        internal static readonly int Request = ProtocolHash.Request(typeof(TRequest).Name, typeof(TResponse).Name);
    }

    public static int GetMessageOpCodeByShortName<T>() => Codes<T>.Message;
    public static int GetRpcOpCodeByShortName<TRequest, TResponse>() => Pair<TRequest, TResponse>.Request;
    public static int GetRespOpCodeByShortName<TResponse>() => Codes<TResponse>.Response;

    public static int GetStableHash(string messageTypeFullName, string? responseTypeFullName = null)
        => responseTypeFullName == null ? ProtocolHash.Message(messageTypeFullName) : ProtocolHash.Request(messageTypeFullName, responseTypeFullName);
}
