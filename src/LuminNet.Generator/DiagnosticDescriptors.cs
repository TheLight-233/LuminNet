using Microsoft.CodeAnalysis;

internal static class DiagnosticDescriptors
{
    public static readonly DiagnosticDescriptor ClassMustBePartial = new(
        "LUMIN001", "Protocol handler class must be partial",
        "Class '{0}' marked with [LuminProtocol] must be declared as partial",
        "LuminNetGenerator", DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor ClassMissingHandleImplementation = new(
        "LUMIN002", "Protocol handler missing Handle implementation",
        "Partial class '{0}' must implement static Handle({1})",
        "LuminNetGenerator", DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor MethodMustBeStatic = new(
        "LUMIN003", "Protocol handler method must be static",
        "Method '{0}' marked with [LuminProtocol] must be static",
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
        "Method '{0}' marked with [LuminProtocol] must not be private or protected",
        "LuminNetGenerator", DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor DuplicateMessageType = new(
        "LUMIN008", "Duplicate message type combination",
        "Combination (message '{0}', response '{1}') is handled multiple times",
        "LuminNetGenerator", DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor MessageTypeEqualsResponseType = new(
        "LUMIN009", "Message type and response type cannot be the same",
        "Message type '{0}' cannot be equal to response type",
        "LuminNetGenerator", DiagnosticSeverity.Error, true);

    public static readonly DiagnosticDescriptor OpCodeCollision = new(
        "LUMIN010", "Protocol op-code collision",
        "Handlers '{0}' and '{1}' hash to the same op-code {2}. Rename one type (op-codes derive from the short type name) to avoid silent mis-routing.",
        "LuminNetGenerator", DiagnosticSeverity.Error, true);
}
