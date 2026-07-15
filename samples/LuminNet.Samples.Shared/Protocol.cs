using LuminNet.Attribute;
using LuminPack.Attribute;

[LuminPackable]
[LuminNetMessage]
[LuminNetRpc(typeof(Response), "Server")]
[LuminNetRpc(typeof(Response2))]
public class Request
{
    public int ID;
}

[LuminPackable]
public class Response
{
    public int ID;
}

[LuminPackable]
public class Response2
{
    public int ID;
}

[LuminPackable]
[LuminNetRpc(typeof(ResponseStruct), "Server")]
public struct RequestStruct
{
    public int ID;
}

[LuminPackable]
public struct ResponseStruct
{
    public int ID;
}

