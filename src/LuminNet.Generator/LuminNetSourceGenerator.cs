using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using LuminNet.Protocol;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace LuminNetGenerator;

[Generator(LanguageNames.CSharp)]
public sealed partial class LuminNetSourceGenerator : IIncrementalGenerator
{
    private const string LUMIN_PROTOCOL_ATTRIBUTE      = "LuminNet.Attribute.LuminProtocolAttribute";
    private const string LUMIN_NET_MESSAGE_ATTRIBUTE   = "LuminNet.Attribute.LuminNetMessageAttribute";
    private const string LUMIN_NET_RPC_ATTRIBUTE       = "LuminNet.Attribute.LuminNetRpcAttribute";
    private const string LUMIN_NET_AUTO_SWITCH_ATTR    = "LuminNet.Attribute.LuminNetAutoSwitchingAttribute";

    private const string SESSION    = "global::LuminNet.Session";
    private const string LUMIN_TASK = "global::LuminThread.LuminTask";
    private const string SERIALIZER = "global::LuminPack.LuminPackSerializer";
    private const string FRAME_W    = "global::LuminNet.LuminNetFrameWriter";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        RegisterServices(context);
        RegisterStandaloneRpcs(context);

        // ── Server pipeline: [LuminProtocol] ──────────────────────────────────
        var protocolDecls = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                LUMIN_PROTOCOL_ATTRIBUTE,
                static (node, _) => node is ClassDeclarationSyntax
                                 or StructDeclarationSyntax
                                 or MethodDeclarationSyntax,
                static (ctx, _) => BuildHandlerInfo(ctx))
            .WithTrackingName("LuminNet.Protocol.Declarations");

        // ── Client pipeline: [LuminNetMessage] ───────────────────────────────
        var msgDecls = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                LUMIN_NET_MESSAGE_ATTRIBUTE,
                static (node, _) => node is TypeDeclarationSyntax,
                static (ctx, _) =>
                {
                    var sym = (ctx.TargetSymbol as ITypeSymbol)!;
                    var fqn = sym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

                    var members = sym.GetMembers()
                        .Where(m => m.DeclaredAccessibility == Accessibility.Public
                                 && !m.IsStatic
                                 && (m is IFieldSymbol { IsReadOnly: false, IsConst: false }
                                     || m is IPropertySymbol { IsIndexer: false, SetMethod: { DeclaredAccessibility: Accessibility.Public, IsInitOnly: false } }))
                        .Select(m =>
                        {
                            string typeFqn = m is IFieldSymbol f
                                ? f.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
                                : ((IPropertySymbol)m).Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                            return new MessageMember(m.Name, typeFqn);
                        })
                        .ToImmutableArray();

                    // [LuminNetMessage(targetServer)] – per-message override
                    string? targetServer = null;
                    var msgAttr = ctx.Attributes.FirstOrDefault();
                    if (msgAttr?.ConstructorArguments.Length > 0)
                        targetServer = msgAttr.ConstructorArguments[0].Value as string;

                    // [LuminNetAutoSwitching(defaultServer)] – type-level default
                    string? defaultTarget = null;
                    var autoAttr = sym.GetAttributes()
                        .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == LUMIN_NET_AUTO_SWITCH_ATTR);
                    if (autoAttr?.ConstructorArguments.Length > 0)
                        defaultTarget = autoAttr.ConstructorArguments[0].Value as string;

                    return new ClientMessageInfo(fqn, sym.Name, members, targetServer, defaultTarget);
                })
            .Collect();

        // ── Client pipeline: [LuminNetRpc] ───────────────────────────────────
        var rpcDecls = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                LUMIN_NET_RPC_ATTRIBUTE,
                static (node, _) => node is TypeDeclarationSyntax,
                static (ctx, _) =>
                {
                    var msgSym   = (ctx.TargetSymbol as ITypeSymbol)!;
                    var msgFqn   = msgSym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                    var msgShort = msgSym.Name;

                    // type-level auto-switch default
                    string? defaultTarget = null;
                    var autoAttr = msgSym.GetAttributes()
                        .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == LUMIN_NET_AUTO_SWITCH_ATTR);
                    if (autoAttr?.ConstructorArguments.Length > 0)
                        defaultTarget = autoAttr.ConstructorArguments[0].Value as string;

                    return ctx.Attributes
                        .Where(a => a.ConstructorArguments.Length > 0 &&
                                    a.ConstructorArguments[0].Value is ITypeSymbol)
                        .Select(a =>
                        {
                            var respSym     = (ITypeSymbol)a.ConstructorArguments[0].Value!;
                            string? perRpc  = a.ConstructorArguments.Length > 1
                                ? a.ConstructorArguments[1].Value as string
                                : null;
                            // per-rpc overrides type-level
                            string? target  = perRpc ?? defaultTarget;
                            return new ClientRpcPair(
                                msgFqn,
                                respSym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                                msgShort,
                                respSym.Name,
                                target,
                                respSym.IsValueType);
                        })
                        .ToImmutableArray();
                })
            .SelectMany(static (pairs, _) => pairs)
            .Collect();

        // ── ParseOptions pipeline: detect Unity vs .NET ──────────────────────
        var parseInfo = context.ParseOptionsProvider
            .Select(static (parseOptions, _) =>
            {
                var csOptions = (CSharpParseOptions)parseOptions;
                bool isUnity  = csOptions.PreprocessorSymbolNames.Contains("UNITY_5_3_OR_NEWER")
                             || csOptions.PreprocessorSymbolNames.Contains("UNITY_2017_1_OR_NEWER")
                             || csOptions.PreprocessorSymbolNames.Contains("UNITY_EDITOR")
                             || csOptions.PreprocessorSymbolNames.Contains("UNITY_STANDALONE");
                return isUnity;
            })
            .WithTrackingName("LuminNet.ParseOptions");

        var allData = protocolDecls.Collect()
            .Combine(msgDecls)
            .Combine(rpcDecls);

        context.RegisterSourceOutput(allData, EmitAll);
        context.RegisterSourceOutput(parseInfo, static (ctx, isUnity) =>
            ctx.AddSource("LuminNetLog.g.cs", EmitLog(isUnity)));
    }

    // ── Hash helpers ──────────────────────────────────────────────────────────

    private static int MsgOpCode(string name) => ProtocolHash.Message(name);
    private static int RpcOpCode(string message, string response) => ProtocolHash.Request(message, response);
    private static int RespOpCode(string name) => ProtocolHash.Response(name);

    private static string UniqueName(string baseName, HashSet<string> used)
    {
        string n = baseName; int s = 2;
        while (!used.Add(n)) n = $"{baseName}_{s++}";
        return n;
    }

    // ── Analysis ──────────────────────────────────────────────────────────────

    private static ProtocolHandlerInfo? BuildHandlerInfo(GeneratorAttributeSyntaxContext ctx)
    {
        var attr      = ctx.Attributes[0];
        var msgType   = attr.ConstructorArguments.Length > 0 ? attr.ConstructorArguments[0].Value as ITypeSymbol : null;
        // arg[1] is either Type response or absent — no bool anymore
        var respType  = attr.ConstructorArguments.Length > 1 ? attr.ConstructorArguments[1].Value as ITypeSymbol : null;

        if (msgType == null) return null;

        var msgFqn    = msgType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var respFqn   = respType?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var msgShort  = msgType.Name;
        var respShort = respType?.Name;

        if (ctx.TargetSymbol is ITypeSymbol typeSymbol)
        {
            bool isPartial = typeSymbol.DeclaringSyntaxReferences
                .Select(r => r.GetSyntax()).OfType<TypeDeclarationSyntax>()
                .Any(s => s.Modifiers.Any(SyntaxKind.PartialKeyword));

            bool hasHandle = typeSymbol.GetMembers("Handle").OfType<IMethodSymbol>().Any(m =>
            {
                if (!m.IsStatic || m.IsAbstract || m.Arity != 0 || m.DeclaredAccessibility != Accessibility.Public ||
                    m.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) != LUMIN_TASK ||
                    m.Parameters.Any(p => p.RefKind != RefKind.None)) return false;
                if (!m.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).OfType<MethodDeclarationSyntax>()
                        .Any(s => s.Modifiers.Any(SyntaxKind.PartialKeyword) && (s.Body != null || s.ExpressionBody != null)))
                    return false;
                var ps = m.Parameters;
                if (ps.Length < 2 || ps.Length > 3) return false;
                if (ps[0].Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) != SESSION) return false;
                if (ps[1].Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) != msgFqn)  return false;
                if (respFqn != null)
                    return ps.Length == 3 &&
                           ps[2].Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == respFqn;
                return ps.Length == 2;
            });

            return new ProtocolHandlerInfo
            {
                Kind                    = HandlerKind.Class,
                Name                    = typeSymbol.Name,
                Namespace               = typeSymbol.ContainingNamespace.IsGlobalNamespace
                    ? null : typeSymbol.ContainingNamespace.ToDisplayString(),
                FullyQualifiedName      = typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                MessageType             = msgFqn,
                ResponseType            = respFqn,
                MessageShortName        = msgShort,
                ResponseShortName       = respShort,
                IsPartial               = isPartial,
                HasHandleImplementation = hasHandle,
                Location                = ((TypeDeclarationSyntax)ctx.TargetNode).Identifier.GetLocation(),
                Accessibility           = Accessibility.Public,
                HandlerIsValueType      = typeSymbol.IsValueType,
                IsMessageStruct         = msgType.IsValueType,
                IsResponseStruct        = respType?.IsValueType ?? false,
                HasUnsupportedSignature = typeSymbol.ContainingType != null ||
                    typeSymbol is INamedTypeSymbol { Arity: > 0 } || respType?.IsValueType == true,
            };
        }

        if (ctx.TargetSymbol is IMethodSymbol method)
        {
            bool sessionIsRef  = method.Parameters.Length > 0 &&
                                  method.Parameters[0].RefKind == RefKind.Ref;
            // ref/in both prevent delegate storage; track separately for call-site generation
            bool messageIsRef  = method.Parameters.Length > 1 &&
                                  method.Parameters[1].RefKind == RefKind.Ref;
            bool responseIsRef  = method.Parameters.Length > 2 &&
                                   method.Parameters[2].RefKind == RefKind.Ref;

            bool isMessageStruct  = msgType.IsValueType;
            bool isResponseStruct = respType?.IsValueType ?? false;
            bool isVoidSync       = method.ReturnType.SpecialType == SpecialType.System_Void;

            // Any by-ref parameter (ref/in on session, message, or response) means we cannot
            // wrap this method in a delegate — dispatch must call it inline instead.
            bool anyByRef = method.Parameters.Any(p => p.RefKind != RefKind.None);
            bool needsInlineDispatch = anyByRef;

            return new ProtocolHandlerInfo
            {
                Kind               = HandlerKind.Method,
                Name               = method.ContainingType.Name,
                Namespace          = method.ContainingNamespace.IsGlobalNamespace
                    ? null : method.ContainingNamespace.ToDisplayString(),
                FullyQualifiedName = method.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                MethodName         = method.Name,
                MessageType        = msgFqn,
                ResponseType       = respFqn,
                MessageShortName   = msgShort,
                ResponseShortName  = respShort,
                IsStatic           = method.IsStatic,
                ReturnType         = method.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                ParameterTypes     = method.Parameters
                    .Select(p => p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))
                    .ToImmutableList(),
                Location           = method.Locations.FirstOrDefault() ?? Location.None,
                Accessibility      = method.DeclaredAccessibility,
                IsVoidSync         = isVoidSync,
                HasUnsupportedSignature = (isVoidSync && method.IsAsync) || method.Arity != 0 ||
                    method.ReturnsByRef || method.ReturnsByRefReadonly ||
                    method.Parameters.Any(p => p.RefKind is not (RefKind.None or RefKind.Ref or RefKind.In)) ||
                    (!isVoidSync && anyByRef) || (isResponseStruct && !responseIsRef),
                SessionIsRef       = sessionIsRef,
                MessageIsRef       = messageIsRef,
                ResponseIsRef      = responseIsRef,
                IsMessageStruct    = isMessageStruct,
                IsResponseStruct   = isResponseStruct,
                NeedsInlineDispatch = needsInlineDispatch,
            };
        }

        return null;
    }

    // ── Validation ────────────────────────────────────────────────────────────

    private static bool ValidateMethod(SourceProductionContext ctx, ProtocolHandlerInfo h)
    {
        bool ok = true;
        if (h.HasUnsupportedSignature)
        {
            ctx.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.UnsupportedHandlerSignature, h.Location, h.MethodName));
            ok = false;
        }
        if (!h.IsStatic)
        {
            ctx.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.MethodMustBeStatic, h.Location, h.MethodName));
            ok = false;
        }
        // Accept LuminTask (async) or void (sync). Anything else is an error.
        bool returnOk = h.ReturnType == LUMIN_TASK || h.ReturnType == "void";
        if (!returnOk)
        {
            ctx.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.MethodMustReturnLuminTask,
                h.Location, h.MethodName, h.ReturnType ?? "void"));
            ok = false;
        }
        var ps = h.ParameterTypes;
        if (ps.Count < 2 || ps.Count > 3)
        {
            ctx.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.MethodParamsMismatch,
                h.Location, h.MethodName, h.MessageType ?? "?", h.ResponseType ?? "null", string.Join(", ", ps)));
            return false;
        }
        if (ps[0] != SESSION)
        {
            ctx.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.MethodFirstParamMustBeSession,
                h.Location, h.MethodName, ps[0]));
            ok = false;
        }
        if (ps[1] != h.MessageType)
        {
            ctx.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.MethodParamsMismatch,
                h.Location, h.MethodName, h.MessageType ?? "?", h.ResponseType ?? "null", string.Join(", ", ps)));
            ok = false;
        }
        if (h.ResponseType != null)
        {
            if (ps.Count != 3 || ps[2] != h.ResponseType)
            {
                ctx.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.MethodParamsMismatch,
                    h.Location, h.MethodName, h.MessageType ?? "?", h.ResponseType, string.Join(", ", ps)));
                ok = false;
            }
        }
        else if (ps.Count != 2)
        {
            ctx.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.MethodParamsMismatch,
                h.Location, h.MethodName, h.MessageType ?? "?", "null", string.Join(", ", ps)));
            ok = false;
        }
        return ok;
    }

    private static Dictionary<(string msgFqn, string? respFqn), ProtocolHandlerInfo> BuildHandlerMap(
        SourceProductionContext ctx, ImmutableArray<ProtocolHandlerInfo?> handlers)
    {
        var classH  = new List<ProtocolHandlerInfo>();
        var methodH = new List<ProtocolHandlerInfo>();

        foreach (var h in handlers)
        {
            if (h is null) continue;
            if (h.Kind == HandlerKind.Class)
            {
                if (h.HasUnsupportedSignature)
                {
                    ctx.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.UnsupportedHandlerType, h.Location, h.Name));
                    continue;
                }
                if (!h.IsPartial)
                {
                    ctx.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.ClassMustBePartial, h.Location, h.Name));
                    continue;
                }
                if (!h.HasHandleImplementation)
                {
                    ctx.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.ClassMissingHandleImplementation,
                        h.Location, h.Name, h.MessageType ?? "object"));
                    continue;
                }
                classH.Add(h);
            }
            else
            {
                if (h.Accessibility is not (Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal))
                {
                    ctx.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.MethodCannotBePrivate, h.Location, h.MethodName));
                    continue;
                }
                if (ValidateMethod(ctx, h)) methodH.Add(h);
            }
        }

        foreach (var h in classH.Concat(methodH).ToList())
        {
            if (h.MessageType != null && h.ResponseType != null && h.MessageType == h.ResponseType)
            {
                ctx.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.MessageTypeEqualsResponseType,
                    h.Location, h.MessageType));
                h.MessageType = null;
            }
        }
        classH.RemoveAll(h => h.MessageType == null);
        methodH.RemoveAll(h => h.MessageType == null);

        var map  = new Dictionary<(string, string?), ProtocolHandlerInfo>();
        var dups = new List<(Location, string, string?)>();
        foreach (var h in classH.Concat(methodH))
        {
            var key = (h.MessageType!, h.ResponseType);
            if (map.TryGetValue(key, out var ex))
            {
                dups.Add((h.Location, h.MessageType!, h.ResponseType));
                dups.Add((ex.Location, ex.MessageType!, ex.ResponseType));
                map.Remove(key);
            }
            else map[key] = h;
        }
        foreach (var (loc, msg, resp) in dups)
            ctx.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.DuplicateMessageType,
                loc, msg, resp ?? "null"));

        return map;
    }

    // ── EmitAll ───────────────────────────────────────────────────────────────

    private static void EmitAll(
        SourceProductionContext ctx,
        ((ImmutableArray<ProtocolHandlerInfo?>,
          ImmutableArray<ClientMessageInfo>),
          ImmutableArray<ClientRpcPair>) raw)
    {
        var ((protocolHandlers, msgTypesArr), rpcPairsArr) = raw;

        var handlerMap  = BuildHandlerMap(ctx, protocolHandlers);
        var clientMsgs  = msgTypesArr.Distinct().OrderBy(x => x.TypeFqn).ToList();
        var clientRpcs  = rpcPairsArr.Distinct()
            .OrderBy(p => p.MessageTypeFqn).ThenBy(p => p.ResponseTypeFqn).ToList();

        if (!ValidateOpCodes(ctx, handlerMap.Values, clientMsgs, clientRpcs)) return;

        var classHandlers  = handlerMap.Values.Where(h => h.Kind == HandlerKind.Class).ToList();
        var methodHandlers = handlerMap.Values.Where(h => h.Kind == HandlerKind.Method).ToList();

        var types = handlerMap.Values.Select(h => h.MessageType!)
            .Concat(handlerMap.Values.Where(h => h.ResponseType != null).Select(h => h.ResponseType!))
            .Concat(clientMsgs.Select(m => m.TypeFqn)).Concat(clientRpcs.Select(p => p.MessageTypeFqn))
            .Concat(clientRpcs.Select(p => p.ResponseTypeFqn)).Distinct().OrderBy(t => t, StringComparer.Ordinal).ToList();

        // Bound the interface map and overload set of each value-type codec.
        var codecs = new Dictionary<string, string>(StringComparer.Ordinal);
        const int codecPage = 64;
        for (int first = 0; first < types.Count; first += codecPage)
        {
            string name = first == 0 ? "ProtocolCodec" : "ProtocolCodec" + (first / codecPage);
            var page = types.GetRange(first, Math.Min(codecPage, types.Count - first));
            foreach (string type in page) codecs.Add(type, "global::LuminNet.Generated." + name);
            ctx.AddSource(name + ".g.cs", EmitCodec(page, name));
        }
        ctx.AddSource("LuminNetRuntime.g.cs", EmitRuntime(classHandlers, methodHandlers, types, codecs));
        ctx.AddSource("LuminNetDispatch.g.cs", EmitDispatch(handlerMap, clientRpcs, codecs));

        if (clientMsgs.Count > 0 || clientRpcs.Count > 0)
            ctx.AddSource("LuminNetSendExtension.g.cs", EmitSendExtension(clientMsgs, clientRpcs, codecs));

        if (handlerMap.Count > 0)
            ctx.AddSource("LuminNetReceiveExtension.g.cs", EmitReceiveExtension(handlerMap, codecs));

        foreach (var h in classHandlers)
            ctx.AddSource($"Handler.{h.FullyQualifiedName.Substring("global::".Length)}.g.cs", EmitClassPartial(h));
    }

    // ── Runtime ───────────────────────────────────────────────────────────────

    private static string EmitRuntime(
        List<ProtocolHandlerInfo> classH,
        List<ProtocolHandlerInfo> methodH, List<string> types, Dictionary<string, string> codecs)
    {
        var sb = new StringBuilder();
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System.Runtime.CompilerServices;");
        sb.AppendLine("namespace LuminNet.Generated {");
        sb.AppendLine("    internal static class LuminNetRuntime {");
        sb.AppendLine("        private static readonly object Gate = new object();");
        sb.AppendLine("        private static bool _initialized;");
        sb.AppendLine();
        sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
        sb.AppendLine("        public static void Initialize(global::LuminNet.Log.ILog? log = null) {");
        sb.AppendLine("            lock (Gate) {");
        sb.AppendLine("            if (_initialized) return;");
        sb.AppendLine("            RegisterCodecs();");
        sb.AppendLine("            global::LuminNet.LuminNetwork.SetLog(log ?? global::LuminNet.Generated.LuminNetLog.CreateDefault());");
        sb.AppendLine("            RegisterHandlers();");
        sb.AppendLine("            global::LuminNet.LuminNetwork.RegisterDispatch(global::LuminNet.Generated.LuminNetDispatch.Dispatch);");
        sb.AppendLine("            _initialized = true;");
        sb.AppendLine("            }");
        sb.AppendLine("        }");
        sb.AppendLine();
        EmitRegistrations(sb, "RegisterCodecs", types.Select(type =>
            $"global::LuminNet.LuminNetCodec<{type}>.Register<{codecs[type]}>();").ToList());
        var registrations = new List<string>();
        foreach (var h in classH)
            registrations.Add($"{h.FullyQualifiedName}.Register();");
        foreach (var h in methodH)
        {
            // Methods with ref/in parameters cannot be stored as delegates — they are called
            // directly by their generated route adapter.
            if (h.NeedsInlineDispatch) continue;

            if (h.ResponseType != null)
            {
                if (h.IsVoidSync)
                    registrations.Add($"global::LuminNet.LuminNetwork.RegisterSyncRpc<{h.MessageType}, {h.ResponseType}>({h.FullyQualifiedName}.{h.MethodName});");
                else
                    registrations.Add($"global::LuminNet.LuminNetwork.RegisterRpc<{h.MessageType}, {h.ResponseType}>({h.FullyQualifiedName}.{h.MethodName});");
            }
            else if (h.IsVoidSync)
                registrations.Add($"global::LuminNet.LuminNetwork.RegisterSync<{h.MessageType}>({h.FullyQualifiedName}.{h.MethodName});");
            else
                registrations.Add($"global::LuminNet.LuminNetwork.Register<{h.MessageType}>({h.FullyQualifiedName}.{h.MethodName});");
        }
        EmitRegistrations(sb, "RegisterHandlers", registrations);
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static void EmitRegistrations(StringBuilder sb, string name, List<string> registrations)
    {
        const int pageSize = 64;
        sb.AppendLine($"        private static void {name}() {{");
        for (int i = 0; i < registrations.Count; i += pageSize) sb.AppendLine($"            {name}{i}();");
        sb.AppendLine("        }");
        for (int first = 0; first < registrations.Count; first += pageSize)
        {
            sb.AppendLine($"        private static void {name}{first}() {{");
            for (int i = first; i < Math.Min(first + pageSize, registrations.Count); i++)
                sb.AppendLine("            " + registrations[i]);
            sb.AppendLine("        }");
        }
    }

    // ── Dispatch ──────────────────────────────────────────────────────────────

    private static string LowerFirst(string s)
        => s.Length == 0 ? s : char.ToLowerInvariant(s[0]) + s.Substring(1);

    private static string EmitReceiveExtension(Dictionary<(string msgFqn, string? respFqn), ProtocolHandlerInfo> handlers, Dictionary<string, string> codecs)
    {
        var sb = new StringBuilder("#nullable enable\nnamespace LuminNet.Generated {\n    internal static class LuminNetReceiveExtension {\n");
        foreach (var h in handlers.Values.OrderBy(h => h.MessageType, StringComparer.Ordinal).ThenBy(h => h.ResponseType, StringComparer.Ordinal))
        {
            string msgArg = (h.MessageIsRef ? "ref " : "") + "message";
            string respArg = (h.ResponseIsRef ? "ref " : "") + "response";
            string args = (h.SessionIsRef ? "ref " : "") + "session, " + msgArg;
            string parameters = $"this {SESSION} session, {(h.MessageIsRef ? "ref " : "")}{h.MessageType} message";
            if (h.ResponseType != null)
            {
                args += ", " + respArg;
                parameters += $", {(h.ResponseIsRef ? "ref " : "")}{h.ResponseType} response";
            }
            string call = $"{h.FullyQualifiedName}.{h.MethodName ?? "Handle"}({args})";
            if (h.IsVoidSync || h.ResponseType == null)
                sb.AppendLine($"        public static {(h.IsVoidSync ? "void" : LUMIN_TASK)} Receive({parameters}) => {call};");
            else
            {
                sb.AppendLine($"        public static async {LUMIN_TASK} Receive({parameters}, int rpcId) {{");
                sb.AppendLine("            try {");
                sb.AppendLine($"                await {call};");
                sb.AppendLine($"                await {FRAME_W}.WriteResponseAsync<{h.ResponseType}, {codecs[h.ResponseType]}>(session.Stream, {RespOpCode(h.ResponseShortName!)}, rpcId, response);");
                sb.AppendLine($"            }} finally {{ global::LuminNet.LuminNetMessagePool<{h.ResponseType}>.ReturnResponse(response); }}");
                sb.AppendLine("        }");
            }
        }
        return sb.AppendLine("    }\n}").ToString();
    }

    // ── LuminNetLog ───────────────────────────────────────────────────────────

    private static string EmitLog(bool isUnity)
    {
        var sb = new StringBuilder();
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System.Runtime.CompilerServices;");
        sb.AppendLine("namespace LuminNet.Generated {");
        sb.AppendLine("    /// <summary>Auto-generated ILog implementation selected by target platform.</summary>");
        sb.AppendLine("    internal static class LuminNetLog {");
        sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
        sb.AppendLine("        public static global::LuminNet.Log.ILog CreateDefault()");

        if (isUnity)
        {
            // Unity: use UnityEngine.Debug which is always available in Unity projects
            sb.AppendLine("            => new UnityLog();");
            sb.AppendLine();
            sb.AppendLine("        private sealed class UnityLog : global::LuminNet.Log.ILog");
            sb.AppendLine("        {");
            sb.AppendLine("            private readonly string _prefix;");
            sb.AppendLine("            public UnityLog(string prefix = \"[LuminNet]\") => _prefix = prefix;");
            sb.AppendLine("            public void Log(string message)        => UnityEngine.Debug.Log($\"{_prefix} {message}\");");
            sb.AppendLine("            public void LogWarning(string message) => UnityEngine.Debug.LogWarning($\"{_prefix} [WARN] {message}\");");
            sb.AppendLine("            public void LogError(string message)   => UnityEngine.Debug.LogError($\"{_prefix} [ERR ] {message}\");");
            sb.AppendLine("        }");
        }
        else
        {
            // .NET: use ConsoleLog which is already defined in ILog.cs
            sb.AppendLine("            => new global::LuminNet.Log.ConsoleLog();");
        }

        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    // ── ClassPartial ──────────────────────────────────────────────────────────

    private static string EmitClassPartial(ProtocolHandlerInfo h)
    {
        var sb = new StringBuilder();
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System.Runtime.CompilerServices;");
        bool hasNs = h.Namespace != null;
        if (hasNs) sb.AppendLine($"namespace {h.Namespace} {{");
        sb.AppendLine($"    partial {(h.HandlerIsValueType ? "struct" : "class")} {h.Name} {{");
        if (h.ResponseType != null)
            sb.AppendLine($"        public static partial {LUMIN_TASK} Handle({SESSION} session, {h.MessageType} request, {h.ResponseType} response);");
        else
            sb.AppendLine($"        public static partial {LUMIN_TASK} Handle({SESSION} session, {h.MessageType} request);");
        sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
        sb.AppendLine("        internal static void Register() {");
        if (h.ResponseType != null)
            sb.AppendLine($"            global::LuminNet.LuminNetwork.RegisterRpc<{h.MessageType}, {h.ResponseType}>(Handle);");
        else
            sb.AppendLine($"            global::LuminNet.LuminNetwork.Register<{h.MessageType}>(Handle);");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        if (hasNs) sb.AppendLine("}");
        return sb.ToString();
    }
}
