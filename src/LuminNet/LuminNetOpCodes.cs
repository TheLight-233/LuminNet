namespace LuminNet;

internal static class LuminNetOpCodes
{
    internal const int Ping       = -1;
    internal const int Pong       = -2;
    internal const int Heartbeat  = -3;

    // Forward:    [4B -10][4B keyLen][key][4B innerOp][4B payloadLen][payload]
    internal const int Forward    = -10;

    // ForwardRpc: [4B -11][4B keyLen][key][4B innerOp][4B clientRpcId][4B payloadLen][payload]
    internal const int ForwardRpc = -11;
}
