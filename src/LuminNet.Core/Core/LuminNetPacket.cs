using LuminPack.Attribute;

namespace LuminNet;

public struct LuminNetPacket<T>
{
    [LuminPackConstructor]
    public LuminNetPacket(int opCode, T data)
    {
        OpCode = opCode;
        Data = data;
    }
    public int OpCode;
    public T Data;
}

public struct LuminNetRpcPacket<T>
{
    [LuminPackConstructor]
    public LuminNetRpcPacket(int opCode, int rpcId, T data)
    {
        OpCode = opCode;
        RpcId = rpcId;
        Data = data;
    }
    public int OpCode;
    public int RpcId;
    public T Data;
}
