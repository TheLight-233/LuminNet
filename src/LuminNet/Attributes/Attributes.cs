using System;

namespace LuminNet.Attribute;

/// <summary>
/// Marks a class/struct/method as a server-side protocol handler.
/// The generated code produces a partial Handle method and registers it with Dispatch.
/// Forwarding is transparent: clients emit Forward/ForwardRpc frames (via
/// [LuminNetMessage("key")] / [LuminNetRpc(typeof(R),"key")] / [LuminNetAutoSwitching]),
/// and Gate's ReceiveLoop pipes them without touching Dispatch at all.
/// Therefore isAutoSwitching on [LuminProtocol] is meaningless and has been removed.
/// </summary>
[AttributeUsage(
    AttributeTargets.Class | AttributeTargets.Struct |
    AttributeTargets.Interface | AttributeTargets.Method,
    AllowMultiple = false, Inherited = false)]
public sealed class LuminProtocolAttribute : System.Attribute
{
    public LuminProtocolAttribute(Type message) { }
    public LuminProtocolAttribute(Type message, Type response) { }
}

/// <summary>
/// Marks a type as a one-way client→server message.
/// targetServer – session key to forward to (Gate pipes the raw frame to that session).
/// Overrides the type-level [LuminNetAutoSwitching] default.
/// </summary>
[AttributeUsage(
    AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Interface,
    AllowMultiple = false, Inherited = false)]
public sealed class LuminNetMessageAttribute : System.Attribute
{
    public LuminNetMessageAttribute(string? targetServer = null) { }
}

/// <summary>
/// Marks a type as a client→server RPC request (awaits a response).
/// response     – the response type.
/// targetServer – optional forwarding key (Gate pipes and awaits Backend reply).
/// Overrides the type-level [LuminNetAutoSwitching] default.
/// </summary>
[AttributeUsage(
    AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Interface,
    AllowMultiple = true, Inherited = false)]
public sealed class LuminNetRpcAttribute : System.Attribute
{
    public LuminNetRpcAttribute(Type response, string? targetServer = null) { }
}

/// <summary>
/// Default forwarding target for all messages on the decorated type.
/// Per-message [LuminNetMessage("key")] / [LuminNetRpc(...,"key")] take priority.
/// </summary>
[AttributeUsage(
    AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Interface,
    AllowMultiple = false, Inherited = false)]
public sealed class LuminNetAutoSwitchingAttribute : System.Attribute
{
    public LuminNetAutoSwitchingAttribute(string targetServer) { }
}
