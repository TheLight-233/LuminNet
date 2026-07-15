using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace LuminNetGenerator;

[Generator(LanguageNames.CSharp)]
public sealed class LuminNetSourceGenerator : IIncrementalGenerator
{
    private const string LUMIN_PROTOCOL_ATTRIBUTE      = "LuminNet.Attribute.LuminProtocolAttribute";
    private const string LUMIN_NET_MESSAGE_ATTRIBUTE   = "LuminNet.Attribute.LuminNetMessageAttribute";
    private const string LUMIN_NET_RPC_ATTRIBUTE       = "LuminNet.Attribute.LuminNetRpcAttribute";
    private const string LUMIN_NET_AUTO_SWITCH_ATTR    = "LuminNet.Attribute.LuminNetAutoSwitchingAttribute";

    private const string SESSION    = "global::LuminNet.Session";
    private const string LUMIN_TASK = "global::LuminThread.LuminTask";
    private const string SERIALIZER = "global::LuminPack.LuminPackSerializer";
    private const string FRAME_W    = "global::LuminNet.LuminNetFrameWriter";
    private const string FRAME_R    = "global::LuminNet.LuminNetFrameReader";
    private const string SER_OPT    = "global::LuminNet.LuminNetwork.SerializerOption";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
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
                                 && m.Kind is SymbolKind.Field or SymbolKind.Property)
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

    private static int ShortHash(string s)
    {
        unchecked
        {
            int h = 5381;
            foreach (char c in s) h = ((h << 5) + h) ^ c;
            // Mask to the non-negative range so a business op-code can NEVER collide with a
            // reserved negative control code (Ping/Pong/Heartbeat/Forward/ForwardRpc).
            // MUST stay identical to LuminNet.Utility.LuminNetOpCodeHelper.ShortHash.
            return h & 0x7FFFFFFF;
        }
    }

    private static int MsgOpCode(string msgShort)     => ShortHash(msgShort);
    private static int RpcOpCode(string msg, string resp)  => ShortHash(msg + "\u2192" + resp);
    private static int RespOpCode(string respShort)   => ShortHash("\u2190" + respShort);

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
                if (!m.IsStatic || m.IsAbstract) return false;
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
                Location                = typeSymbol.Locations.FirstOrDefault() ?? Location.None,
                Accessibility           = Accessibility.Public,
                HandlerIsValueType      = typeSymbol.IsValueType,
            };
        }

        if (ctx.TargetSymbol is IMethodSymbol method)
        {
            bool sessionIsRef  = method.Parameters.Length > 0 &&
                                  method.Parameters[0].RefKind == RefKind.Ref;
            // ref/in both prevent delegate storage; track separately for call-site generation
            bool messageIsRef  = method.Parameters.Length > 1 &&
                                  method.Parameters[1].RefKind == RefKind.Ref;
            bool messageIsByRef = method.Parameters.Length > 1 &&
                                  (method.Parameters[1].RefKind == RefKind.Ref ||
                                   method.Parameters[1].RefKind == RefKind.In);
            bool responseIsRef  = method.Parameters.Length > 2 &&
                                   method.Parameters[2].RefKind == RefKind.Ref;
            bool responseIsByRef = method.Parameters.Length > 2 &&
                                   (method.Parameters[2].RefKind == RefKind.Ref ||
                                    method.Parameters[2].RefKind == RefKind.In);

            bool isMessageStruct  = msgType.IsValueType;
            bool isResponseStruct = respType?.IsValueType ?? false;
            bool isVoidSync       = method.ReturnType.SpecialType == SpecialType.System_Void;

            // Any by-ref parameter (ref/in on session, message, or response) means we cannot
            // wrap this method in a delegate — dispatch must call it inline instead.
            bool anyByRef = sessionIsRef || messageIsByRef || responseIsByRef;
            bool needsInlineDispatch = isVoidSync && anyByRef;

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
                if (!h.IsPartial)
                {
                    ctx.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.ClassMustBePartial, h.Location, h.Name));
                    continue;
                }
                if (!h.HasHandleImplementation)
                    ctx.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.ClassMissingHandleImplementation,
                        h.Location, h.Name, h.MessageType ?? "object"));
                classH.Add(h);
            }
            else
            {
                if (h.Accessibility == Accessibility.Private)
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

        // Detect request op-code collisions: two distinct handlers whose short names hash to
        // the same wire op-code would otherwise surface only as an opaque duplicate-case error
        // in the generated switch. Report it at the handler location instead.
        var byOpCode = new Dictionary<int, ProtocolHandlerInfo>();
        foreach (var h in map.Values)
        {
            int oc = h.ResponseShortName == null
                ? MsgOpCode(h.MessageShortName!)
                : RpcOpCode(h.MessageShortName!, h.ResponseShortName!);
            if (byOpCode.TryGetValue(oc, out var other))
                ctx.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.OpCodeCollision, h.Location,
                    $"{h.MessageType}/{h.ResponseType ?? "void"}",
                    $"{other.MessageType}/{other.ResponseType ?? "void"}", oc));
            else
                byOpCode[oc] = h;
        }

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

        var classHandlers  = handlerMap.Values.Where(h => h.Kind == HandlerKind.Class).ToList();
        var methodHandlers = handlerMap.Values.Where(h => h.Kind == HandlerKind.Method).ToList();

        var respShorts = clientRpcs
            .Select(p => (fqn: p.ResponseTypeFqn, shortName: p.ResponseShortName, isStruct: p.IsResponseStruct))
            .Distinct()
            .OrderBy(x => x.shortName)
            .ToList();

        ctx.AddSource("LuminNetRuntime.g.cs",   EmitRuntime(classHandlers, methodHandlers));
        ctx.AddSource("LuminNetDispatch.g.cs",  EmitDispatch(handlerMap, respShorts));

        if (clientMsgs.Count > 0 || clientRpcs.Count > 0)
            ctx.AddSource("LuminNetSendExtension.g.cs", EmitSendExtension(clientMsgs, clientRpcs));

        if (handlerMap.Count > 0)
            ctx.AddSource("LuminNetReceiveExtension.g.cs", EmitReceiveExtension(handlerMap));

        foreach (var h in classHandlers)
            ctx.AddSource($"{h.Name}.g.cs", EmitClassPartial(h));
    }

    // ── Runtime ───────────────────────────────────────────────────────────────
    // ── Runtime ───────────────────────────────────────────────────────────────

    private static string EmitRuntime(
        List<ProtocolHandlerInfo> classH,
        List<ProtocolHandlerInfo> methodH)
    {
        var sb = new StringBuilder();
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System.Runtime.CompilerServices;");
        sb.AppendLine("namespace LuminNet.Generated {");
        sb.AppendLine("    public static class LuminNetRuntime {");
        sb.AppendLine("        private static int _initialized;");
        sb.AppendLine();
        sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
        sb.AppendLine("        public static void Initialize(global::LuminNet.Log.ILog? log = null) {");
        sb.AppendLine("            bool first = global::System.Threading.Interlocked.CompareExchange(");
        sb.AppendLine("                ref _initialized, 1, 0) == 0;");
        sb.AppendLine("            if (!first) return;");
        sb.AppendLine("            global::LuminNet.LuminNetwork.SetLog(log ?? global::LuminNet.Generated.LuminNetLog.CreateDefault());");
        sb.AppendLine("            RegisterHandlers();");
        sb.AppendLine("            global::LuminNet.LuminNetwork.RegisterDispatch(global::LuminNet.Generated.LuminNetDispatch.Dispatch);");
        sb.AppendLine("            global::LuminNet.LuminNetwork.RegisterForwardedRpcDispatch(global::LuminNet.Generated.LuminNetDispatch.DispatchForwardedRpc);");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
        sb.AppendLine("        private static void RegisterHandlers() {");
        foreach (var h in classH)
            sb.AppendLine($"            {h.FullyQualifiedName}.Register();");
        foreach (var h in methodH)
        {
            // Methods with ref/in parameters cannot be stored as delegates — they are called
            // inline directly inside the generated Dispatch switch, so no registration needed.
            if (h.NeedsInlineDispatch) continue;

            if (h.ResponseType != null)
            {
                if (h.IsVoidSync)
                    sb.AppendLine($"            global::LuminNet.LuminNetwork.RegisterSyncRpc<{h.MessageType}, {h.ResponseType}>({h.FullyQualifiedName}.{h.MethodName});");
                else
                    sb.AppendLine($"            global::LuminNet.LuminNetwork.RegisterRpc<{h.MessageType}, {h.ResponseType}>({h.FullyQualifiedName}.{h.MethodName});");
            }
            else if (h.IsVoidSync)
                sb.AppendLine($"            global::LuminNet.LuminNetwork.RegisterSync<{h.MessageType}>({h.FullyQualifiedName}.{h.MethodName});");
            else
                sb.AppendLine($"            global::LuminNet.LuminNetwork.Register<{h.MessageType}>({h.FullyQualifiedName}.{h.MethodName});");
        }
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    // ── Dispatch ──────────────────────────────────────────────────────────────

    private static string EmitDispatch(
        Dictionary<(string msgFqn, string? respFqn), ProtocolHandlerInfo> handlerMap,
        List<(string fqn, string shortName, bool isStruct)> respTypes)
    {
        var sb   = new StringBuilder();
        var used = new HashSet<string>(StringComparer.Ordinal);

        var enumLines   = new List<string>();
        var caseBlocks  = new List<string>(); // Dispatch（普通节点/Backend）switch cases
        var fwdRpcCases = new List<string>(); // ForwardedRpcDispatch（Gate 侧）switch cases
        // Track which response opcodes have already had their CompleteRpc case emitted.
        // Multiple request types may share the same response type (same respOc), so we only
        // emit the enum entry and switch case once.
        var respOcSeen  = new HashSet<int>();

        // Only emit CompleteRpc cases for response types that appear in [LuminNetRpc] declarations.
        // A project that is purely a server has no [LuminNetRpc] entries and should not get
        // CompleteRpc cases at all — those are client-side only.
        var sorted = handlerMap.Keys
            .OrderBy(k => k.msgFqn).ThenBy(k => k.respFqn).ToList();

        foreach (var key in sorted)
        {
            var h = handlerMap[key];

            if (key.respFqn == null)
            {
                // ── 单向消息 ─────────────────────────────────────────────────
                string en = UniqueName(h.MessageShortName!, used);
                int    oc = MsgOpCode(h.MessageShortName!);
                enumLines.Add($"        {en} = {oc},");

                if (h.IsVoidSync)
                {
                    // ── 同步 void 方法 ────────────────────────────────────────
                    string sessionArg = h.SessionIsRef ? "ref session" : "session";
                    if (h.IsMessageStruct)
                    {
                        // struct：直接 new，不用缓存池，直接调用 handler
                        string msgArg = h.MessageIsRef ? "ref msg" : "msg";
                        caseBlocks.Add(
                            $"                case {oc}: {{\n" +
                            $"                    int __plen = await {FRAME_R}.ReadLengthAsync(buffer);\n" +
                            $"                    var __rbuf = global::System.Buffers.ArrayPool<byte>.Shared.Rent(__plen);\n" +
                            $"                    try {{\n" +
                            $"                        await {FRAME_R}.ReadExactAsync(buffer, __rbuf, 0, __plen, default);\n" +
                            $"                        var msg = new {h.MessageType}();\n" +
                            $"                        {SERIALIZER}.Deserialize(__rbuf.AsSpan(0, __plen), ref msg, {SER_OPT});\n" +
                            $"                        {h.FullyQualifiedName}.{h.MethodName}({sessionArg}, {msgArg});\n" +
                            $"                    }} finally {{ global::System.Buffers.ArrayPool<byte>.Shared.Return(__rbuf); }}\n" +
                             "                    break; }");
                    }
                    else
                    {
                        // class：从缓存池取，用完归还，直接调用 handler
                        caseBlocks.Add(
                            $"                case {oc}: {{\n" +
                            $"                    int __plen = await {FRAME_R}.ReadLengthAsync(buffer);\n" +
                            $"                    var __rbuf = global::System.Buffers.ArrayPool<byte>.Shared.Rent(__plen);\n" +
                            $"                    try {{\n" +
                            $"                        await {FRAME_R}.ReadExactAsync(buffer, __rbuf, 0, __plen, default);\n" +
                            $"                        var msg = global::LuminNet.LuminNetMessagePool<{h.MessageType}>.Rent();\n" +
                            $"                        try {{\n" +
                            $"                            {SERIALIZER}.Deserialize(__rbuf.AsSpan(0, __plen), ref msg, {SER_OPT});\n" +
                            $"                            {h.FullyQualifiedName}.{h.MethodName}({sessionArg}, msg);\n" +
                            $"                        }} finally {{ global::LuminNet.LuminNetMessagePool<{h.MessageType}>.Return(msg); }}\n" +
                            $"                    }} finally {{ global::System.Buffers.ArrayPool<byte>.Shared.Return(__rbuf); }}\n" +
                             "                    break; }");
                    }
                }
                else
                {
                    // ── 异步 LuminTask 方法（原有逻辑）────────────────────────
                    // Backend 本地处理：从 stream 读 payloadLen+payload，反序列化，Handle
                    caseBlocks.Add(
                        $"                case {oc}: {{\n" +
                        $"                    int __plen = await {FRAME_R}.ReadLengthAsync(buffer);\n" +
                        $"                    var __rbuf = global::System.Buffers.ArrayPool<byte>.Shared.Rent(__plen);\n" +
                        $"                    try {{\n" +
                        $"                        await {FRAME_R}.ReadExactAsync(buffer, __rbuf, 0, __plen, default);\n" +
                        $"                        var msg = global::LuminNet.LuminNetMessagePool<{h.MessageType}>.Rent();\n" +
                        $"                        try {{\n" +
                        $"                            {SERIALIZER}.Deserialize(__rbuf.AsSpan(0, __plen), ref msg, {SER_OPT});\n" +
                        $"                            await session.Receive(msg);\n" +
                        $"                        }} finally {{ global::LuminNet.LuminNetMessagePool<{h.MessageType}>.Return(msg); }}\n" +
                        $"                    }} finally {{ global::System.Buffers.ArrayPool<byte>.Shared.Return(__rbuf); }}\n" +
                         "                    break; }");
                }
            }
            else
            {
                // ── RPC ──────────────────────────────────────────────────────
                string en     = UniqueName(h.MessageShortName! + "For" + h.ResponseShortName, used);
                int    oc     = RpcOpCode(h.MessageShortName!, h.ResponseShortName!);
                int    respOc = RespOpCode(h.ResponseShortName!);
                enumLines.Add($"        {en} = {oc},");

                // The response opcode is shared by all RPC handlers returning the same response type.
                // Only add the enum entry and CompleteRpc case once per unique respOc value.
                bool respOcIsNew = respOcSeen.Add(respOc);
                if (respOcIsNew)
                {
                    string ren = UniqueName("Res" + h.ResponseShortName!, used);
                    enumLines.Add($"        {ren} = {respOc},");
                }

                // ── generate the request-handling case ──
                string sessionArg = h.SessionIsRef ? "ref session" : "session";
                // ref/in message: pass "ref msg" only for ref (in can be passed without modifier)
                string msgArg     = h.MessageIsRef ? "ref msg" : "msg";
                // ref response: pass "ref resp" only for ref
                string respArg    = h.ResponseIsRef ? "ref resp" : "resp";

                if (h.IsVoidSync)
                {
                    // ── 同步 void RPC ─────────────────────────────────────────
                    string msgAlloc  = h.IsMessageStruct
                        ? $"var msg  = new {h.MessageType}();"
                        : $"var msg  = global::LuminNet.LuminNetMessagePool<{h.MessageType}>.Rent();";
                    string respAlloc = h.IsResponseStruct
                        ? $"var resp = new {h.ResponseType}();"
                        : $"var resp = global::LuminNet.LuminNetMessagePool<{h.ResponseType}>.Rent();";

                    if (h.IsMessageStruct && h.IsResponseStruct)
                    {
                        caseBlocks.Add(
                            $"                case {oc}: {{\n" +
                            $"                    int __rpcId = await {FRAME_R}.ReadInt32Async(buffer);\n" +
                            $"                    int __plen  = await {FRAME_R}.ReadLengthAsync(buffer);\n" +
                            $"                    var __rbuf  = global::System.Buffers.ArrayPool<byte>.Shared.Rent(__plen);\n" +
                            $"                    try {{\n" +
                            $"                        await {FRAME_R}.ReadExactAsync(buffer, __rbuf, 0, __plen, default);\n" +
                            $"                        {msgAlloc}\n" +
                            $"                        {SERIALIZER}.Deserialize(__rbuf.AsSpan(0, __plen), ref msg, {SER_OPT});\n" +
                            $"                        {respAlloc}\n" +
                            $"                        {h.FullyQualifiedName}.{h.MethodName}({sessionArg}, {msgArg}, {respArg});\n" +
                            $"                        await {FRAME_W}.WriteRpcAsync(session.Stream, {respOc}, __rpcId, resp);\n" +
                            $"                    }} finally {{ global::System.Buffers.ArrayPool<byte>.Shared.Return(__rbuf); }}\n" +
                             "                    break; }");
                    }
                    else if (h.IsMessageStruct)
                    {
                        // struct msg + class resp — only resp needs pool
                        caseBlocks.Add(
                            $"                case {oc}: {{\n" +
                            $"                    int __rpcId = await {FRAME_R}.ReadInt32Async(buffer);\n" +
                            $"                    int __plen  = await {FRAME_R}.ReadLengthAsync(buffer);\n" +
                            $"                    var __rbuf  = global::System.Buffers.ArrayPool<byte>.Shared.Rent(__plen);\n" +
                            $"                    try {{\n" +
                            $"                        await {FRAME_R}.ReadExactAsync(buffer, __rbuf, 0, __plen, default);\n" +
                            $"                        {msgAlloc}\n" +
                            $"                        {SERIALIZER}.Deserialize(__rbuf.AsSpan(0, __plen), ref msg, {SER_OPT});\n" +
                            $"                        {respAlloc}\n" +
                            $"                        try {{\n" +
                            $"                            {h.FullyQualifiedName}.{h.MethodName}({sessionArg}, {msgArg}, {respArg});\n" +
                            $"                            await {FRAME_W}.WriteRpcAsync(session.Stream, {respOc}, __rpcId, resp);\n" +
                            $"                        }} finally {{ global::LuminNet.LuminNetMessagePool<{h.ResponseType}>.Return(resp); }}\n" +
                            $"                    }} finally {{ global::System.Buffers.ArrayPool<byte>.Shared.Return(__rbuf); }}\n" +
                             "                    break; }");
                    }
                    else if (h.IsResponseStruct)
                    {
                        // class msg + struct resp — only msg needs pool
                        caseBlocks.Add(
                            $"                case {oc}: {{\n" +
                            $"                    int __rpcId = await {FRAME_R}.ReadInt32Async(buffer);\n" +
                            $"                    int __plen  = await {FRAME_R}.ReadLengthAsync(buffer);\n" +
                            $"                    var __rbuf  = global::System.Buffers.ArrayPool<byte>.Shared.Rent(__plen);\n" +
                            $"                    try {{\n" +
                            $"                        await {FRAME_R}.ReadExactAsync(buffer, __rbuf, 0, __plen, default);\n" +
                            $"                        {msgAlloc}\n" +
                            $"                        try {{\n" +
                            $"                            {SERIALIZER}.Deserialize(__rbuf.AsSpan(0, __plen), ref msg, {SER_OPT});\n" +
                            $"                            {respAlloc}\n" +
                            $"                            {h.FullyQualifiedName}.{h.MethodName}({sessionArg}, {msgArg}, {respArg});\n" +
                            $"                            await {FRAME_W}.WriteRpcAsync(session.Stream, {respOc}, __rpcId, resp);\n" +
                            $"                        }} finally {{ global::LuminNet.LuminNetMessagePool<{h.MessageType}>.Return(msg); }}\n" +
                            $"                    }} finally {{ global::System.Buffers.ArrayPool<byte>.Shared.Return(__rbuf); }}\n" +
                             "                    break; }");
                    }
                    else
                    {
                        // class msg + class resp
                        caseBlocks.Add(
                            $"                case {oc}: {{\n" +
                            $"                    int __rpcId = await {FRAME_R}.ReadInt32Async(buffer);\n" +
                            $"                    int __plen  = await {FRAME_R}.ReadLengthAsync(buffer);\n" +
                            $"                    var __rbuf  = global::System.Buffers.ArrayPool<byte>.Shared.Rent(__plen);\n" +
                            $"                    try {{\n" +
                            $"                        await {FRAME_R}.ReadExactAsync(buffer, __rbuf, 0, __plen, default);\n" +
                            $"                        {msgAlloc}\n" +
                            $"                        {respAlloc}\n" +
                            $"                        try {{\n" +
                            $"                            {SERIALIZER}.Deserialize(__rbuf.AsSpan(0, __plen), ref msg, {SER_OPT});\n" +
                            $"                            {h.FullyQualifiedName}.{h.MethodName}({sessionArg}, {msgArg}, {respArg});\n" +
                            $"                            await {FRAME_W}.WriteRpcAsync(session.Stream, {respOc}, __rpcId, resp);\n" +
                            $"                        }} finally {{\n" +
                            $"                            global::LuminNet.LuminNetMessagePool<{h.MessageType}>.Return(msg);\n" +
                            $"                            global::LuminNet.LuminNetMessagePool<{h.ResponseType}>.Return(resp);\n" +
                            $"                        }}\n" +
                            $"                    }} finally {{ global::System.Buffers.ArrayPool<byte>.Shared.Return(__rbuf); }}\n" +
                             "                    break; }");
                    }
                }
                else
                {
                    // ── 异步 LuminTask RPC（原有逻辑）────────────────────────
                    caseBlocks.Add(
                        $"                case {oc}: {{\n" +
                        $"                    int __rpcId = await {FRAME_R}.ReadInt32Async(buffer);\n" +
                        $"                    int __plen  = await {FRAME_R}.ReadLengthAsync(buffer);\n" +
                        $"                    var __rbuf  = global::System.Buffers.ArrayPool<byte>.Shared.Rent(__plen);\n" +
                        $"                    try {{\n" +
                        $"                        await {FRAME_R}.ReadExactAsync(buffer, __rbuf, 0, __plen, default);\n" +
                        $"                        var msg  = global::LuminNet.LuminNetMessagePool<{h.MessageType}>.Rent();\n" +
                        $"                        var resp = global::LuminNet.LuminNetMessagePool<{h.ResponseType}>.Rent();\n" +
                        $"                        try {{\n" +
                        $"                            {SERIALIZER}.Deserialize(__rbuf.AsSpan(0, __plen), ref msg, {SER_OPT});\n" +
                        $"                            await session.Receive(msg, resp, __rpcId);\n" +
                        $"                        }} finally {{ global::LuminNet.LuminNetMessagePool<{h.MessageType}>.Return(msg); }}\n" +
                        $"                    }} finally {{ global::System.Buffers.ArrayPool<byte>.Shared.Return(__rbuf); }}\n" +
                         "                    break; }");
                }

                // RPC 响应 case（客户端侧 CompleteRpc）— 每个 respOc 只生成一次
                if (respOcIsNew)
                {
                    string __dataDecl = h.IsResponseStruct
                        ? $"{h.ResponseType} __data = default;"
                        : $"{h.ResponseType}? __data = null;";
                    caseBlocks.Add(
                        $"                case {respOc}: {{\n" +
                        $"                    int __rpcId = await {FRAME_R}.ReadInt32Async(buffer);\n" +
                        $"                    int __plen  = await {FRAME_R}.ReadLengthAsync(buffer);\n" +
                        $"                    var __rbuf  = global::System.Buffers.ArrayPool<byte>.Shared.Rent(__plen);\n" +
                        $"                    try {{\n" +
                        $"                        await {FRAME_R}.ReadExactAsync(buffer, __rbuf, 0, __plen, default);\n" +
                        $"                        {__dataDecl}\n" +
                        $"                        {SERIALIZER}.Deserialize(__rbuf.AsSpan(0, __plen), ref __data, {SER_OPT});\n" +
                        $"                        session.CompleteRpc(__rpcId, __data);\n" +
                        $"                    }} finally {{ global::System.Buffers.ArrayPool<byte>.Shared.Return(__rbuf); }}\n" +
                         "                    break; }");
                }

                // ForwardedRpcDispatch（Gate 节点）
                fwdRpcCases.Add(
                    $"                case {oc}: {{\n" +
                    $"                    var __resp = await targetSession.SendRpcRaw<{h.ResponseType}>({oc}, rawReq, rawReqLen);\n" +
                    $"                    await {FRAME_W}.WriteRpcAsync(clientSession.Stream, {respOc}, clientRpcId, __resp);\n" +
                     "                    break; }");
            }
        }

        // Build a set of response FQNs that are value types (structs) from the [LuminNetRpc]
        // declarations themselves — works for both pure-client and mixed projects.
        var respStructFqns = new HashSet<string>(
            respTypes.Where(r => r.isStruct).Select(r => r.fqn),
            StringComparer.Ordinal);

        // 纯客户端 RPC 响应 case（只有 [LuminNetRpc] 无服务端 handler）
        foreach (var (fqn, shortName, _) in respTypes)
        {
            int    respOc  = RespOpCode(shortName);
            bool   hasCase = handlerMap.Any(kvp => kvp.Key.respFqn == fqn);
            if (!hasCase)
            {
                string ren = UniqueName("Res" + shortName, used);
                enumLines.Add($"        {ren} = {respOc},");
                // respTypes only holds [LuminNetRpc]-only entries — look up struct info from
                // the type registry. We track this via a separate respStructFqns set built above.
                bool __isRespStruct = respStructFqns.Contains(fqn);
                string __dataDecl2  = __isRespStruct ? $"{fqn} __data = default;" : $"{fqn}? __data = null;";
                caseBlocks.Add(
                    $"                case {respOc}: {{\n" +
                    $"                    int __rpcId = await {FRAME_R}.ReadInt32Async(buffer);\n" +
                    $"                    int __plen  = await {FRAME_R}.ReadLengthAsync(buffer);\n" +
                    $"                    var __rbuf  = global::System.Buffers.ArrayPool<byte>.Shared.Rent(__plen);\n" +
                    $"                    try {{\n" +
                    $"                        await {FRAME_R}.ReadExactAsync(buffer, __rbuf, 0, __plen, default);\n" +
                    $"                        {__dataDecl2}\n" +
                    $"                        {SERIALIZER}.Deserialize(__rbuf.AsSpan(0, __plen), ref __data, {SER_OPT});\n" +
                    $"                        session.CompleteRpc(__rpcId, __data);\n" +
                    $"                    }} finally {{ global::System.Buffers.ArrayPool<byte>.Shared.Return(__rbuf); }}\n" +
                     "                    break; }");
            }
        }

        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System.Runtime.CompilerServices;");
        sb.AppendLine("namespace LuminNet.Generated {");

        sb.AppendLine("    public enum LuminNetOpCode {");
        foreach (var line in enumLines) sb.AppendLine(line);
        sb.AppendLine("    }");
        sb.AppendLine();

        sb.AppendLine("    public static class LuminNetDispatch {");

        // ── 普通 Dispatch（所有节点）────────────────────────────────────────
        sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
        sb.AppendLine($"        public static async {LUMIN_TASK} Dispatch({SESSION} session, int opCode, global::System.IO.Stream buffer) {{");
        sb.AppendLine("            switch (opCode) {");
        foreach (var block in caseBlocks) sb.AppendLine(block);
        sb.AppendLine("                default:");
        sb.AppendLine("                    global::LuminNet.LuminNetwork.WarnUnknownOpCode(opCode);");
        sb.AppendLine("                    break;");
        sb.AppendLine("            }");
        sb.AppendLine("        }");
        sb.AppendLine();

        // ── ForwardedRpcDispatch（Gate 节点：ReceiveLoop 已读出 rawReq，在此路由到 Backend）
        // 签名：(clientSession, targetSession, innerOp, clientRpcId, rawReq, rawReqLen)
        sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
        sb.AppendLine($"        public static async {LUMIN_TASK} DispatchForwardedRpc(");
        sb.AppendLine($"            {SESSION} clientSession, {SESSION} targetSession,");
        sb.AppendLine($"            int opCode, int clientRpcId, byte[] rawReq, int rawReqLen) {{");
        if (fwdRpcCases.Count > 0)
        {
            sb.AppendLine("            switch (opCode) {");
            foreach (var block in fwdRpcCases) sb.AppendLine(block);
            sb.AppendLine("                default:");
            sb.AppendLine("                    global::LuminNet.LuminNetwork.WarnUnknownOpCode(opCode);");
            sb.AppendLine("                    break;");
            sb.AppendLine("            }");
        }
        else
        {
            sb.AppendLine("            global::LuminNet.LuminNetwork.WarnUnknownOpCode(opCode);");
        }
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string EmitSendExtension(
        List<ClientMessageInfo> msgTypes,
        List<ClientRpcPair> rpcPairs)
    {
        var sb = new StringBuilder();
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System.Runtime.CompilerServices;");
        sb.AppendLine("namespace LuminNet.Generated {");
        sb.AppendLine("    public static class LuminNetSendExtension {");

        // ── 单向 Send ──────────────────────────────────────────────────────────
        //
        // 无 targetKey → 普通 Send（WriteMessageAsync：serialize → ArrayPool frame → write）
        // 有 targetKey → WriteForwardMessageAsync：serialize payload，拼 Forward 帧写出，全程 ArrayPool，0GC
        foreach (var info in msgTypes)
        {
            int     oc        = MsgOpCode(info.ShortName);
            string? targetKey = info.TargetServer ?? info.DefaultTargetServer;

            // 重载1：传入已构造的对象
            sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
            if (targetKey != null)
            {
                sb.AppendLine($"        public static {LUMIN_TASK} Send{info.ShortName}(this {SESSION} session, {info.TypeFqn} message)");
                sb.AppendLine($"            => {FRAME_W}.WriteForwardMessageAsync(session.Stream, \"{targetKey}\", {oc}, message);");
            }
            else
            {
                sb.AppendLine($"        public static {LUMIN_TASK} Send{info.ShortName}(this {SESSION} session, {info.TypeFqn} message)");
                sb.AppendLine($"            => session.Send(message, {oc});");
            }
            sb.AppendLine();

            // 重载2：字段参数（0GC，从池取消息填字段后序列化，归还）
            if (info.Members.Length > 0)
            {
                var paramList = string.Join(", ", info.Members.Select(m => $"{m.TypeFqn} {LowerFirst(m.Name)}"));
                sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
                sb.AppendLine($"        public static async {LUMIN_TASK} Send{info.ShortName}(this {SESSION} session, {paramList})");
                sb.AppendLine("        {");
                sb.AppendLine($"            var __msg = global::LuminNet.LuminNetMessagePool<{info.TypeFqn}>.Rent();");
                foreach (var m in info.Members)
                    sb.AppendLine($"            __msg.{m.Name} = {LowerFirst(m.Name)};");
                sb.AppendLine("            try {");
                if (targetKey != null)
                    sb.AppendLine($"                await {FRAME_W}.WriteForwardMessageAsync(session.Stream, \"{targetKey}\", {oc}, __msg);");
                else
                    sb.AppendLine($"                await session.Send(__msg, {oc});");
                sb.AppendLine("            } finally {");
                sb.AppendLine($"                global::LuminNet.LuminNetMessagePool<{info.TypeFqn}>.Return(__msg);");
                sb.AppendLine("            }");
                sb.AppendLine("        }");
                sb.AppendLine();
            }
        }

        // ── RPC Send ───────────────────────────────────────────────────────────
        //
        // 无 targetKey → 普通 SendRpc（WriteRpcAsync → ArrayPool frame，0GC）
        // 有 targetKey → WriteForwardRpcMessageAsync：serialize，拼 ForwardRpc 帧，Gate pipe 到 Backend
        //   Gate ReceiveLoop 收到 ForwardRpc 后调 ForwardedRpcDispatch，await Backend 回包，写回 Client
        var msgInfoByFqn = msgTypes.ToDictionary(m => m.TypeFqn);

        foreach (var pair in rpcPairs)
        {
            int     oc        = RpcOpCode(pair.MessageShortName, pair.ResponseShortName);
            string? targetKey = pair.TargetServer;

            // 重载1：传入对象
            sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
            if (targetKey != null)
            {
                // 客户端发 ForwardRpc 帧：Gate ReceiveLoop 识别后透明转发+等待回包
                // 这里 client 不用 SendRpc（不在 targetSession 上等），
                // 而是直接发 ForwardRpc 帧，Gate 替它等，Gate 等完把结果用 clientRpcId 写回
                // 因此客户端需要先分配 rpcId 并等待 CompleteRpc，
                // 最简实现：client 仍用 SendRpc（分配 clientRpcId 并等），
                // 发出的是 ForwardRpc 帧（不是普通 RPC 帧），Gate pipe 后用该 clientRpcId 写回
                sb.AppendLine($"        public static {LUMIN_TASK}<{pair.ResponseTypeFqn}> Send{pair.MessageShortName}For{pair.ResponseShortName}(this {SESSION} session, {pair.MessageTypeFqn} message)");
                sb.AppendLine($"            => session.SendRpcForwarded<{pair.MessageTypeFqn}, {pair.ResponseTypeFqn}>(message, {oc}, \"{targetKey}\");");
            }
            else
            {
                sb.AppendLine($"        public static {LUMIN_TASK}<{pair.ResponseTypeFqn}> Send{pair.MessageShortName}For{pair.ResponseShortName}(this {SESSION} session, {pair.MessageTypeFqn} message)");
                sb.AppendLine($"            => session.SendRpc<{pair.MessageTypeFqn}, {pair.ResponseTypeFqn}>(message, {oc});");
            }
            sb.AppendLine();

            // 重载2：字段参数（0GC）
            if (msgInfoByFqn.TryGetValue(pair.MessageTypeFqn, out var info) && info.Members.Length > 0)
            {
                var paramList = string.Join(", ", info.Members.Select(m => $"{m.TypeFqn} {LowerFirst(m.Name)}"));
                sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
                sb.AppendLine($"        public static async {LUMIN_TASK}<{pair.ResponseTypeFqn}> Send{pair.MessageShortName}For{pair.ResponseShortName}(this {SESSION} session, {paramList})");
                sb.AppendLine("        {");
                sb.AppendLine($"            var __msg = global::LuminNet.LuminNetMessagePool<{pair.MessageTypeFqn}>.Rent();");
                foreach (var m in info.Members)
                    sb.AppendLine($"            __msg.{m.Name} = {LowerFirst(m.Name)};");
                sb.AppendLine("            try {");
                if (targetKey != null)
                    sb.AppendLine($"                return await session.SendRpcForwarded<{pair.MessageTypeFqn}, {pair.ResponseTypeFqn}>(__msg, {oc}, \"{targetKey}\");");
                else
                    sb.AppendLine($"                return await session.SendRpc<{pair.MessageTypeFqn}, {pair.ResponseTypeFqn}>(__msg, {oc});");
                sb.AppendLine("            } finally {");
                sb.AppendLine($"                global::LuminNet.LuminNetMessagePool<{pair.MessageTypeFqn}>.Return(__msg);");
                sb.AppendLine("            }");
                sb.AppendLine("        }");
                sb.AppendLine();
            }
        }

        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string LowerFirst(string s)
        => s.Length == 0 ? s : char.ToLowerInvariant(s[0]) + s.Substring(1);

    // ── ReceiveExtension（服务端侧）───────────────────────────────────────────
    // Rules:
    //   1. All extension methods are named "Receive" regardless of sync/async.
    //   2. Sync void handlers  → public static void Receive(...)
    //      Async LuminTask     → public static async LuminTask Receive(...)
    //   3. NeedsInlineDispatch methods are called directly inside the Dispatch switch;
    //      no Receive extension is emitted for them (it would never be called).
    //   4. Multiple RPC handlers sharing the same Response type produce the same
    //      async Receive(msg, resp, rpcId) signature — emit it only once per
    //      (ResponseType, RpcOpCode) combination.
    //   5. ref/in parameters are NOT allowed on async methods — only sync methods
    //      may carry ref/in, and we pass them through correctly.

    private static string EmitReceiveExtension(
        Dictionary<(string msgFqn, string? respFqn), ProtocolHandlerInfo> handlerMap)
    {
        var sb = new StringBuilder();
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System.Runtime.CompilerServices;");
        sb.AppendLine("namespace LuminNet.Generated {");
        sb.AppendLine("    public static class LuminNetReceiveExtension {");

        var sorted = handlerMap.Keys
            .OrderBy(k => k.msgFqn).ThenBy(k => k.respFqn).ToList();

        // Track (ResponseType fqn, respOc) pairs already emitted for async RPC Receive overloads.
        // Multiple request types may share the same Response type; we only emit that overload once.
        var asyncRpcReceiveSeen = new HashSet<(string, int)>();

        foreach (var key in sorted)
        {
            var h = handlerMap[key];

            if (key.respFqn == null)
            {
                // ── 单向消息 ──────────────────────────────────────────────────
                if (h.IsVoidSync)
                {
                    // NeedsInlineDispatch: dispatch already calls the handler directly,
                    // so we still emit a Receive helper for completeness (manual call).
                    // ref/in params are fine here because this is a sync (non-async) method.
                    string msgRefParam = h.MessageIsRef ? $"ref {h.MessageType}" : $"{h.MessageType}";
                    string sessionRef  = h.SessionIsRef ? "ref " : "";
                    string sessionArg  = h.SessionIsRef ? "ref session" : "session";
                    string msgArg      = h.MessageIsRef ? "ref message" : "message";

                    sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
                    sb.AppendLine($"        public static void Receive(this {SESSION} session, {msgRefParam} message) {{");
                    sb.AppendLine($"            {h.FullyQualifiedName}.{h.MethodName}({sessionArg}, {msgArg});");
                    sb.AppendLine("        }");
                    sb.AppendLine();
                }
                else
                {
                    // Async — no ref/in allowed on async methods
                    sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
                    sb.AppendLine($"        public static async {LUMIN_TASK} Receive(this {SESSION} session, {h.MessageType} message) {{");
                    if (h.Kind == HandlerKind.Class)
                        sb.AppendLine($"            await {h.FullyQualifiedName}.Handle(session, message);");
                    else
                        sb.AppendLine($"            await {h.FullyQualifiedName}.{h.MethodName}(session, message);");
                    sb.AppendLine("        }");
                    sb.AppendLine();
                }
            }
            else
            {
                // ── RPC ───────────────────────────────────────────────────────
                int respOc = RespOpCode(h.ResponseShortName!);

                if (h.IsVoidSync)
                {
                    // Sync void RPC — ref/in allowed, generate sync void Receive.
                    // NeedsInlineDispatch methods also get this helper for manual use.
                    // Build parameter and argument strings honoring ref on any type.
                    string msgRefParam  = h.MessageIsRef  ? $"ref {h.MessageType}"  : $"{h.MessageType}";
                    string respRefParam = h.ResponseIsRef ? $"ref {h.ResponseType}" : $"{h.ResponseType}";
                    string sessionArg   = h.SessionIsRef  ? "ref session"  : "session";
                    string msgArg       = h.MessageIsRef  ? "ref message"  : "message";
                    string respArg      = h.ResponseIsRef ? "ref response" : "response";

                    if (h.IsResponseStruct)
                    {
                        // struct response: caller owns it (stack-allocated), write RPC back async.
                        // We can't make this whole method async because of ref params, so we split:
                        // the sync handler fills the response struct, then we return a LuminTask
                        // for the network write — but that would require async with ref which is
                        // illegal.  Solution: generate a sync Receive that takes a pre-allocated
                        // resp out-param, and let Dispatch handle the WriteRpcAsync inline.
                        // Here we just emit the void helper that fills response.
                        sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
                        sb.AppendLine($"        public static void Receive(this {SESSION} session, {msgRefParam} message, {respRefParam} response) {{");
                        sb.AppendLine($"            {h.FullyQualifiedName}.{h.MethodName}({sessionArg}, {msgArg}, {respArg});");
                        sb.AppendLine("        }");
                        sb.AppendLine();
                    }
                    else
                    {
                        // class response: same — sync void, Dispatch handles pool + WriteRpcAsync.
                        sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
                        sb.AppendLine($"        public static void Receive(this {SESSION} session, {msgRefParam} message, {respRefParam} response) {{");
                        sb.AppendLine($"            {h.FullyQualifiedName}.{h.MethodName}({sessionArg}, {msgArg}, {respArg});");
                        sb.AppendLine("        }");
                        sb.AppendLine();
                    }
                }
                else
                {
                    // Async LuminTask RPC — no ref/in parameters allowed.
                    // Multiple request types can share the same Response type, producing the
                    // same Receive(msg, resp, rpcId) signature.  Only emit it once.
                    var asyncKey = (h.ResponseType!, respOc);
                    if (asyncRpcReceiveSeen.Add(asyncKey))
                    {
                        string handlerCall = h.Kind == HandlerKind.Class
                            ? $"{h.FullyQualifiedName}.Handle(session, message, response)"
                            : $"{h.FullyQualifiedName}.{h.MethodName}(session, message, response)";

                        sb.AppendLine("        [MethodImpl(MethodImplOptions.AggressiveInlining)]");
                        sb.AppendLine($"        public static async {LUMIN_TASK} Receive(this {SESSION} session, {h.MessageType} message, {h.ResponseType} response, int rpcId) {{");
                        sb.AppendLine("            try {");
                        sb.AppendLine($"                await {handlerCall};");
                        sb.AppendLine($"                await {FRAME_W}.WriteRpcAsync(session.Stream, {respOc}, rpcId, response);");
                        sb.AppendLine("            } finally {");
                        sb.AppendLine($"                global::LuminNet.LuminNetMessagePool<{h.ResponseType}>.Return(response);");
                        sb.AppendLine("            }");
                        sb.AppendLine("        }");
                        sb.AppendLine();
                    }
                }
            }
        }

        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    // ── LuminNetLog ───────────────────────────────────────────────────────────

    private static string EmitLog(bool isUnity)
    {
        var sb = new StringBuilder();
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System.Runtime.CompilerServices;");
        sb.AppendLine("namespace LuminNet.Generated {");
        sb.AppendLine("    /// <summary>Auto-generated ILog implementation selected by target platform.</summary>");
        sb.AppendLine("    public static class LuminNetLog {");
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