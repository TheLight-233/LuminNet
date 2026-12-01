using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace LuminNetGenerator;

public enum HandlerKind { Class, Method }

public sealed class ProtocolHandlerInfo
{
    public HandlerKind Kind { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Namespace { get; set; }
    public string FullyQualifiedName { get; set; } = string.Empty;
    public string? MessageType { get; set; }
    public string? ResponseType { get; set; }
    public string? MessageShortName { get; set; }
    public string? ResponseShortName { get; set; }
    public Location Location { get; set; } = Location.None;
    public bool IsPartial { get; set; }
    public bool HasHandleImplementation { get; set; }
    public string? MethodName { get; set; }
    public bool IsStatic { get; set; }
    public string? ReturnType { get; set; }
    public ImmutableList<string> ParameterTypes { get; set; } = ImmutableList<string>.Empty;
    public Accessibility Accessibility { get; set; }

    public bool HasUnsupportedSignature { get; set; }

    /// <summary>True if this is a synchronous void method (not LuminTask).</summary>
    public bool IsVoidSync { get; set; }

    /// <summary>Whether the Session parameter uses ref (RefKind.Ref).</summary>
    public bool SessionIsRef { get; set; }

    /// <summary>Whether the Message parameter uses ref (RefKind.Ref).</summary>
    public bool MessageIsRef { get; set; }

    /// <summary>Whether the Response parameter uses ref (RefKind.Ref).</summary>
    public bool ResponseIsRef { get; set; }

    /// <summary>True if the message type is a value type (struct). Structs skip the message pool.</summary>
    public bool IsMessageStruct { get; set; }

    /// <summary>True if the message type is a value type (struct). Structs skip the response pool.</summary>
    public bool IsResponseStruct { get; set; }

    /// <summary>True if the [LuminProtocol] handler type itself is a struct (emit `partial struct`).</summary>
    public bool HandlerIsValueType { get; set; }

    /// <summary>
    /// True when the handler has any ref/in parameter, meaning it cannot be stored as a delegate.
    /// Dispatch must call it inline instead of going through a registered Action/Func cache.
    /// </summary>
    public bool NeedsInlineDispatch { get; set; }

    // IsAutoSwitching removed: [LuminProtocol] is always a local handler.
    // Forwarding is handled entirely in ReceiveLoopAsync before Dispatch is called.
}
