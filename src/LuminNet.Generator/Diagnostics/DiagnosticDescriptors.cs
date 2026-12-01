using Microsoft.CodeAnalysis;

internal static class DiagnosticDescriptors
{
    public static readonly DiagnosticDescriptor ClassMustBePartial = new(
        "LUMIN001", "Protocol handler class must be partial",
        "Class '{0}' marked with [LuminProtocol] must be declared as partial",
        "LuminNetGenerator", DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor ClassMissingHandleImplementation = new(
        "LUMIN002", "Protocol handler missing Handle implementation",
        "Partial type '{0}' must implement public static partial LuminTask Handle(Session, {1}, …)",
        "LuminNetGenerator", DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor MethodMustBeStatic = new(
        "LUMIN003", "Protocol handler method must be static",
        "Protocol handler '{0}' must be static",
        "LuminNetGenerator", DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor MethodMustReturnLuminTask = new(
        "LUMIN004", "Protocol handler method must return LuminTask or void",
        "Method '{0}' must return LuminTask (async) or void (sync), found '{1}'",
        "LuminNetGenerator", DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor MethodParamsMismatch = new(
        "LUMIN005", "Protocol handler method parameters mismatch",
        "Method '{0}' parameters do not match message '{1}' / response '{2}'. Found: [{3}]",
        "LuminNetGenerator", DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor MethodFirstParamMustBeSession = new(
        "LUMIN006", "Protocol handler method first parameter must be Session",
        "Method '{0}' first parameter must be Session, found '{1}'",
        "LuminNetGenerator", DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor MethodCannotBePrivate = new(
        "LUMIN007", "Protocol handler method cannot be private",
        "Protocol handler '{0}' must be accessible from generated code in this assembly",
        "LuminNetGenerator", DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor DuplicateMessageType = new(
        "LUMIN008", "Duplicate message type combination",
        "Combination (message '{0}', response '{1}') is handled multiple times",
        "LuminNetGenerator", DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor MessageTypeEqualsResponseType = new(
        "LUMIN009", "Message type and response type cannot be the same",
        "Message type '{0}' cannot be equal to response type",
        "LuminNetGenerator", DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor UnsupportedHandlerSignature = new(
        "LUMIN011", "Unsupported handler signature",
        "Handler '{0}' must be non-generic and use synchronous void or LuminTask without a ref return. Only synchronous handlers can use ref/in. Struct responses require ref.",
        "LuminNetGenerator", DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor UnsupportedHandlerType = new(
        "LUMIN012", "Unsupported protocol handler type",
        "Type-level handler '{0}' must be a non-generic top-level type with no response or a reference-type response. Use a method-level handler for struct responses.",
        "LuminNetGenerator", DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor OpCodeCollision = new(
        "LUMIN010", "Protocol op-code collision",
        "Handlers '{0}' and '{1}' hash to the same op-code {2}. Rename one type (op-codes derive from the short type name) to avoid silent mis-routing.",
        "LuminNetGenerator", DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor InvalidRpcProtocol = new(
        "LUMIN014", "Invalid standalone message or RPC protocol", "{0}",
        "LuminNetGenerator", DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor InvalidRpcHandler = new(
        "LUMIN015", "Invalid standalone message or RPC handler", "{0}",
        "LuminNetGenerator", DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor DuplicateRpcRoute = new(
        "LUMIN016", "Conflicting standalone protocol handlers",
        "Handler '{0}' uses the same operation code as '{1}' ({2}). Each operation code must have one handler in this assembly.",
        "LuminNetGenerator", DiagnosticSeverity.Error, true);
}
