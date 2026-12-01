using LuminNet;
using LuminNet.Attribute;

namespace Samples.Protocols;

[LuminNetAutoSwitching("Server")]
public class Request : IMessage, IRpc<Response>
{
    public int ID;
}

public class Response
{
    public int ID;
}
