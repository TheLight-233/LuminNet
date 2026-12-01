using LuminNet.Attribute;
using LuminPack.Attribute;

namespace Samples.Legacy;

[LuminPackable]
[LuminNetMessage("Server")]
[LuminNetRpc(typeof(Response), "Server")]
[LuminNetRpc(typeof(Response2))]
public partial class Request
{
    public int ID;
}

[LuminPackable]
public partial class Response
{
    public int ID;
}

[LuminPackable]
public partial class Response2
{
    public int ID;
}

[LuminPackable]
[LuminNetRpc(typeof(ResponseStruct), "Server")]
public partial struct RequestStruct
{
    public int ID;
}

[LuminPackable]
public partial struct ResponseStruct
{
    public int ID;
}
