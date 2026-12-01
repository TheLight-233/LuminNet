using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using LuminNet.Protocol;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace LuminNetGenerator;

public sealed partial class LuminNetSourceGenerator
{
    private static INamedTypeSymbol[] RpcMarkers(ITypeSymbol type) => type.AllInterfaces
        .Where(i => i.OriginalDefinition.ToDisplayString() == "LuminNet.IRpc<TResponse>").ToArray();

    private static bool IsMessage(ITypeSymbol type) => type.AllInterfaces.Any(i => i.ToDisplayString() == "LuminNet.IMessage");
    private static bool IsProtocol(ITypeSymbol type) => IsMessage(type) || RpcMarkers(type).Length != 0;
    private static int MessageCode(INamedTypeSymbol type) => ProtocolHash.Message("message:" + Name(type));

    private static bool IsHandlerCandidate(SyntaxNode node)
    {
        if (node is not MethodDeclarationSyntax method || method.ParameterList.Parameters.Count == 0) return false;
        if (method.Identifier.ValueText == "Handle") return true;
        if (method.Parent is not ClassDeclarationSyntax type) return false;
        string name = type.Identifier.ValueText;
        return name.EndsWith("Handler", StringComparison.Ordinal) || name.EndsWith("Handlers", StringComparison.Ordinal);
    }

    private static void RegisterStandaloneRpcs(IncrementalGeneratorInitializationContext context)
    {
        var requests = context.SyntaxProvider.CreateSyntaxProvider(
            static (n, _) => n is TypeDeclarationSyntax { BaseList: not null } and not InterfaceDeclarationSyntax,
            static (c, ct) => c.SemanticModel.GetDeclaredSymbol((TypeDeclarationSyntax)c.Node, ct) is INamedTypeSymbol type &&
                IsProtocol(type) ? type : null).Where(static t => t != null).Collect();
        var handlers = context.SyntaxProvider.CreateSyntaxProvider(
            static (n, _) => IsHandlerCandidate(n),
            static (c, ct) =>
            {
                var method = c.SemanticModel.GetDeclaredSymbol((MethodDeclarationSyntax)c.Node, ct) as IMethodSymbol;
                if (method == null || method.PartialImplementationPart != null) return null;
                if (method.Name != "Handle" &&
                    (!method.ContainingType.IsStatic || !method.IsStatic || method.DeclaredAccessibility != Accessibility.Public ||
                     method.IsExtensionMethod || method.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == LUMIN_PROTOCOL_ATTRIBUTE)))
                    return null;
                return method.Parameters.Any(p => IsProtocol(p.Type)) ? method : null;
            }).Where(static m => m != null).Collect();
        context.RegisterSourceOutput(requests.Combine(handlers), static (ctx, input) =>
        {
            var protocols = new Dictionary<INamedTypeSymbol, bool>(SymbolEqualityComparer.Default);
            var signatures = new HashSet<string>(StringComparer.Ordinal);
            foreach (var type in input.Left)
                if (type != null && !protocols.ContainsKey(type))
                    protocols.Add(type, EmitStandaloneProtocol(ctx, type, signatures));
            EmitStandaloneHandlers(ctx, input.Right, protocols);
        });
    }

    private static void Report(SourceProductionContext ctx, DiagnosticDescriptor descriptor, ISymbol symbol, params object[] args) =>
        ctx.ReportDiagnostic(Diagnostic.Create(descriptor, symbol.Locations.FirstOrDefault(), args));

    private sealed class WireShape
    {
        internal readonly (ITypeSymbol Type, string Member)[] Fields;
        internal readonly Func<string[], string> Construct;

        internal WireShape((ITypeSymbol Type, string Member)[] fields, Func<string[], string> construct)
            => (Fields, Construct) = (fields, construct);
    }

    // A field-wise request has a single construction path shared by its sender and decoder.
    // Only public stored data crosses the wire; methods and computed properties are local.
    private static WireShape? Shape(INamedTypeSymbol type)
    {
        if (type.Arity != 0 || type.IsAbstract || type.IsRefLikeType || type.TypeKind is not (TypeKind.Class or TypeKind.Struct) ||
            type.BaseType?.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType)) return null;
        var fields = new List<(ITypeSymbol Type, string Member)>();
        var writable = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in type.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic))
        {
            if (f.AssociatedSymbol is IPropertySymbol { GetMethod.DeclaredAccessibility: Accessibility.Public } p)
            {
                fields.Add((p.Type, p.Name));
                if (p.SetMethod?.DeclaredAccessibility == Accessibility.Public) writable.Add(p.Name);
            }
            else if (f.DeclaredAccessibility == Accessibility.Public && !f.IsImplicitlyDeclared)
            {
                fields.Add((f.Type, f.Name));
                if (!f.IsReadOnly) writable.Add(f.Name);
            }
            else return null;
        }
        if (fields.Any(f => FieldKind(f.Type) == null)) return null;
        string name = Name(type);
        var accessible = type.InstanceConstructors.Where(c => c.DeclaredAccessibility == Accessibility.Public).ToArray();
        if (type.IsRecord && fields.Count != 0)
        {
            var candidates = accessible.Where(c => c.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is RecordDeclarationSyntax) &&
                c.Parameters.Length == fields.Count && c.Parameters.All(p =>
                p.RefKind == RefKind.None && fields.Any(f => f.Member == p.Name && SymbolEqualityComparer.Default.Equals(f.Type, p.Type)))).ToArray();
            if (candidates.Length == 1)
                return new WireShape(candidates[0].Parameters.Select(p => (p.Type, p.Name)).ToArray(),
                    args => $"new {name}({string.Join(", ", args)})");
        }
        if (writable.Count != fields.Count || !accessible.Any(c => c.Parameters.Length == 0)) return null;
        return new WireShape(fields.ToArray(), args => $"new {name} {{ " +
            string.Join(", ", fields.Select((f, i) => $"@{f.Member} = {args[i]}")) + " }");
    }

    private static string ProtocolType(INamedTypeSymbol request) => Name(request) + "RpcProtocol";

    private static bool EmitStandaloneProtocol(SourceProductionContext ctx, INamedTypeSymbol request, HashSet<string> signatures)
    {
        bool Error(string message)
        {
            Report(ctx, DiagnosticDescriptors.InvalidRpcProtocol, request, message);
            return false;
        }
        var markers = RpcMarkers(request);
        if (markers.Length > 1 || request.ContainingType != null || request.Arity != 0 ||
            request.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is TypeDeclarationSyntax t && t.Modifiers.Any(m => m.ValueText == "file")))
        {
            return Error("Use a top-level, non-generic protocol with IMessage, one IRpc<TResponse>, or both.");
        }
        var reply = markers.SingleOrDefault()?.TypeArguments[0];
        var defaultRoute = request.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == LUMIN_NET_AUTO_SWITCH_ATTR);
        string? routeKey = defaultRoute?.ConstructorArguments.FirstOrDefault().Value as string;
        if (defaultRoute != null && string.IsNullOrEmpty(routeKey))
            return Error("LuminNetAutoSwitching requires a nonempty Gate alias.");
        var shape = Shape(request);
        if (shape == null)
        {
            return Error($"Request '{request.Name}' needs a positional record constructor or public writable fields or auto-properties and a public parameterless constructor. Every stored field needs a supported wire type.");
        }
        var replyShape = reply != null && FieldKind(reply) == null && reply.NullableAnnotation != NullableAnnotation.Annotated &&
            reply is INamedTypeSymbol rt && rt.DeclaringSyntaxReferences.Length != 0 ? Shape(rt) : null;
        if (reply != null && FieldKind(reply) == null && replyShape == null)
        {
            return Error($"Unsupported reply '{reply}'. Use a scalar, record, supported model, or concrete reply with public stored fields in the protocol project.");
        }
        // Each direction owns its codec, including RPCs that return the request type.
        string req = Name(request);
        string generated = request.Name + "RpcProtocol";
        if (request.ContainingNamespace.GetTypeMembers(generated).Length != 0)
        {
            return Error($"'{generated}' already exists in this namespace.");
        }
        var sb = new StringBuilder("#nullable enable\n#pragma warning disable CS0436\n");
        bool ns = !request.ContainingNamespace.IsGlobalNamespace;
        if (ns) sb.AppendLine($"namespace {request.ContainingNamespace.ToDisplayString()} {{");
        sb.AppendLine($"{(request.DeclaredAccessibility == Accessibility.Public ? "public" : "internal")} static class {generated} {{");
        var newSignatures = new List<string>();
        if (IsMessage(request))
        {
            sb.AppendLine($"    public const int MessageCode = {MessageCode(request)};");
            EmitStandaloneClient(sb, request, shape, null, "Send" + request.Name, routeKey, newSignatures);
        }
        if (reply != null)
        {
            string res = Name(reply);
            sb.AppendLine($"    public const int RequestCode = {ProtocolHash.Request("rpc:" + req, res)};");
            sb.AppendLine($"    public const int ReplyCode = {ProtocolHash.Response("rpc:" + req + ":" + res)};");
            string methodName = request.Name.EndsWith("Request", StringComparison.Ordinal) && request.Name.Length > 7
                ? request.Name.Substring(0, request.Name.Length - 7) : request.Name;
            EmitStandaloneClient(sb, request, shape, res, methodName + "Async", routeKey, newSignatures);
            sb.AppendLine($"    public static {LUMIN_TASK} WriteReply({SESSION} session, int id, in {res} reply) =>");
            sb.AppendLine($"        {FRAME_W}.WriteResponseAsync<{res}, Codec1>(session.Stream, ReplyCode, id, reply);");
            sb.AppendLine($"    public static int WriteResponse({Writer} output, in {res} response) => global::LuminNet.LuminNetCodec<{res}>.Write<Codec1>(output, in response);");
            EmitStandaloneCodec(sb, res, replyShape, reply, 1);
        }
        var local = new HashSet<string>(StringComparer.Ordinal);
        foreach (string signature in newSignatures)
            if (signatures.Contains(signature) || !local.Add(signature))
                return Error($"Generated client overload '{signature}' conflicts. Rename the request or change the conflicting field signature.");
        signatures.UnionWith(local);
        sb.AppendLine($"    public static int WriteRequest({Writer} output, in {req} request) => global::LuminNet.LuminNetCodec<{req}>.Write<Codec0>(output, in request);");
        sb.AppendLine($"    public static {req} ReadRequest({Span} payload) {{");
        sb.AppendLine($"        {req} request = default!; global::LuminNet.LuminNetCodec<{req}>.Read<Codec0>(payload, ref request); return request; }}");
        EmitStandaloneCodec(sb, req, shape, null, 0);
        sb.AppendLine("}");
        if (ns) sb.AppendLine("}");
        ctx.AddSource(request.ToDisplayString() + ".Request.g.cs", sb.ToString());
        return true;
    }

    private static void EmitStandaloneClient(StringBuilder sb, INamedTypeSymbol request, WireShape shape, string? res,
        string clientMethod, string? routeKey, List<string> signatures)
    {
        string req = Name(request);
        string common = res == null ? "Send" : "SendRpc";
        string result = res == null ? LUMIN_TASK : $"{LUMIN_TASK}<{res}>";
        string defaultRoute = Literal(routeKey);
        // A field-only call must be unambiguous when the caller omits route and cancellation.
        string ns = request.ContainingNamespace.ToDisplayString() + ".";
        signatures.Add(ns + clientMethod + "(" + string.Join(",", shape.Fields.Select(f => Name(f.Type))) + ")");
        signatures.Add(ns + clientMethod + "(" + req + ")");
        signatures.Add(ns + common + "(" + req + ")");
        var used = new HashSet<string>(StringComparer.Ordinal);
        string Fresh(string name)
        {
            while (!used.Add(name)) name += "_";
            return "@" + name;
        }
        var args = shape.Fields.Select(f => Fresh(LowerFirst(f.Member))).ToArray();
        string session = Fresh("session"), token = Fresh("cancellationToken"), route = Fresh("route");
        var parameters = shape.Fields.Select((f, i) => Name(f.Type) + " " + args[i]).ToList();
        parameters.Insert(0, $"this {SESSION} {session}");
        if (res != null) parameters.Add($"{Token} {token} = default");
        parameters.Add($"string? {route} = {defaultRoute}");
        string byRef = request.IsValueType ? "in " : "";
        string optionalToken = res == null ? "" : $", {Token} cancellationToken = default";
        string objectParameters = $"this {SESSION} session, {byRef}{req} request{optionalToken}, string? route = {defaultRoute}";
        sb.AppendLine($"    public static {result} @{clientMethod}({string.Join(", ", parameters)}) =>");
        sb.AppendLine($"        {common}({session}, {shape.Construct(args)}, {(res == null ? "" : token + ", ")}{route});");
        sb.AppendLine($"    public static {result} @{clientMethod}({objectParameters}) => {common}(session, {byRef}request, {(res == null ? "" : "cancellationToken, ")}route);");
        sb.AppendLine($"    public static {result} {common}({objectParameters}) =>");
        sb.AppendLine(res == null
            ? $"        {FRAME_W}.WriteMessageAsync<{req}, Codec0>(session.Stream, MessageCode, request, route);"
            : $"        session.Call<{req}, {res}, Codec0, Codec1>(in request, RequestCode, ReplyCode, route, cancellationToken);");
    }

    private static void EmitStandaloneCodec(StringBuilder sb, string name, WireShape? shape, ITypeSymbol? scalar, int index)
    {
        var fields = shape == null ? new[] { (Type: scalar!, Field: "value") }
            : shape.Fields.Select(f => (f.Type, Field: "value.@" + f.Member)).ToArray();
        string contract = fields.All(f => Width(f.Type) != 0) ? "IFixedRpcCodec" : "ILuminNetCodec";
        sb.AppendLine($"    private readonly struct Codec{index} : global::LuminNet.{contract}<{name}> {{");
        EmitFieldsCodec(sb, name, fields, index, shape?.Construct);
        sb.AppendLine("    }");
    }

    private static void EmitStandaloneHandlers(SourceProductionContext ctx, IEnumerable<IMethodSymbol?> methods,
        Dictionary<INamedTypeSymbol, bool> protocols)
    {
        var routes = new List<string>();
        var codes = new Dictionary<int, IMethodSymbol>();
        var bodies = new StringBuilder();
        foreach (var method in methods)
        {
            if (method == null) continue;
            bool withSession = Name(method.Parameters[0].Type) == SESSION;
            int first = withSession ? 1 : 0;
            var p = method.Parameters[first];
            if (p.Type is not INamedTypeSymbol request || !IsProtocol(request))
            {
                var misplaced = method.Parameters.First(x => IsProtocol(x.Type));
                Report(ctx, DiagnosticDescriptors.InvalidRpcHandler, misplaced,
                    $"Move the protocol parameter '{misplaced.Name}' to the first parameter of '{method.Name}', or place it immediately after a LuminNet.Session.");
                continue;
            }
            var markers = RpcMarkers(request);
            if (markers.Length > 1) continue;
            if (protocols.TryGetValue(request, out bool validProtocol))
            {
                if (!validProtocol) continue;
            }
            else if (!request.ContainingNamespace.GetTypeMembers(request.Name + "RpcProtocol").Any(t =>
                SymbolEqualityComparer.Default.Equals(t.ContainingAssembly, request.ContainingAssembly)))
            {
                Report(ctx, DiagnosticDescriptors.InvalidRpcHandler, p,
                    $"No generated protocol for '{request}'. Reference LuminNet.Generator in the project that declares the concrete request.");
                continue;
            }
            if (!method.IsStatic)
            {
                Report(ctx, DiagnosticDescriptors.MethodMustBeStatic, method, method.Name);
                continue;
            }
            if (!Accessible(method.ContainingType))
            {
                Report(ctx, DiagnosticDescriptors.InvalidRpcHandler, method, $"Declare '{method.Name}' in an accessible, non-generic type.");
                continue;
            }
            if (method.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal))
            {
                Report(ctx, DiagnosticDescriptors.MethodCannotBePrivate, method, method.Name);
                continue;
            }
            var reply = markers.SingleOrDefault()?.TypeArguments[0];
            var output = method.Parameters.Length == first + 2 ? method.Parameters[first + 1] : null;
            bool async = method.ReturnType is INamedTypeSymbol task && (task.ContainingNamespace.ToDisplayString(), task.Name) is
                ("LuminThread", "LuminTask") or ("System.Threading.Tasks", "Task" or "ValueTask");
            var actualReturn = async ? ((INamedTypeSymbol)method.ReturnType).TypeArguments.FirstOrDefault() :
                method.ReturnsVoid ? null : method.ReturnType;
            bool oneWay = IsMessage(request) && actualReturn == null && method.Parameters.Length == first + 1;
            bool byReturn = reply != null && SymbolEqualityComparer.Default.Equals(actualReturn, reply);
            bool byParameter = reply != null && actualReturn == null && output != null &&
                SymbolEqualityComparer.Default.Equals(output.Type, reply) && (output.RefKind is RefKind.Ref or RefKind.Out ||
                (output.RefKind == RefKind.None && CanConstructReply(reply)));
            bool validRefs = method.Parameters.All(x => x.RefKind == RefKind.None || !async) &&
                p.RefKind is RefKind.None or RefKind.In or RefKind.Ref &&
                (!withSession || method.Parameters[0].RefKind is RefKind.None or RefKind.In or RefKind.Ref);
            if (method.IsAbstract || method.IsVirtual || method.Arity != 0 || method.IsAsync && method.ReturnsVoid ||
                method.ReturnsByRef || method.ReturnsByRefReadonly || !validRefs ||
                !(oneWay || byReturn && method.Parameters.Length == first + 1 || byParameter))
            {
                var forms = new List<string>();
                if (IsMessage(request)) forms.Add($"{method.Name}([Session,] {request.Name} message) returning void or a non-generic task");
                if (reply != null)
                {
                    string fill = CanConstructReply(reply) ? $"{reply.Name} response" : $"ref {reply.Name} response";
                    forms.Add($"{method.Name}([Session,] {request.Name} request) returning {reply.Name} or its task, or void {method.Name}([Session,] {request.Name} request, {fill})");
                }
                Report(ctx, DiagnosticDescriptors.InvalidRpcHandler, method,
                    $"Expected a non-generic static {string.Join(" or ", forms)}. Only synchronous handlers can take in/ref/out parameters.");
                continue;
            }
            int code = oneWay ? MessageCode(request) : ProtocolHash.Request("rpc:" + Name(request), Name(reply!));
            if (codes.TryGetValue(code, out var prior))
            {
                Report(ctx, DiagnosticDescriptors.DuplicateRpcRoute, method, method.ToDisplayString(), prior.ToDisplayString(), code);
                continue;
            }
            codes.Add(code, method);
            string protocol = ProtocolType(request);
            int index = routes.Count;
            routes.Add($"({protocol}.{(oneWay ? "MessageCode" : "RequestCode")}, (global::LuminNet.LuminNetDispatchHandler)Dispatch{index})");
            bodies.AppendLine($"    private static {LUMIN_TASK} Dispatch{index}({SESSION} session, int op, int id, {Span} payload) {{");
            bodies.AppendLine(oneWay
                ? "        if (id != 0) throw new global::System.IO.InvalidDataException(\"Expected a one-way message.\");"
                : "        if (id == 0) throw new global::System.IO.InvalidDataException(\"Expected an RPC request.\");");
            bodies.AppendLine($"        var request = {protocol}.ReadRequest(payload);");
            if (async)
            {
                bodies.AppendLine($"        return Invoke{index}(session, id, request); }}");
                bodies.AppendLine($"    private static async {LUMIN_TASK} Invoke{index}({SESSION} session, int id, {Name(request)} request) {{");
            }
            var arguments = new List<string>();
            if (withSession)
            {
                // Rebinding a ref Session parameter in business code must not redirect the reply.
                bool mutable = method.Parameters[0].RefKind == RefKind.Ref;
                if (mutable) bodies.AppendLine("        var peer = session;");
                arguments.Add(RefArgument(method.Parameters[0], mutable ? "peer" : "session"));
            }
            arguments.Add(RefArgument(p, "request"));
            if (output != null)
            {
                string initial = output.RefKind != RefKind.Out && CanConstructReply(output.Type) ? "new " + Name(output.Type) + "()" : "default!";
                bodies.AppendLine($"        {Name(output.Type)} reply = {initial};");
                arguments.Add(RefArgument(output, "reply"));
            }
            string invoke = $"{Name(method.ContainingType)}.@{method.Name}({string.Join(", ", arguments)})";
            bodies.AppendLine($"        {(byReturn ? "var reply = " : "")}{(async ? "await " : "")}{invoke};");
            if (!oneWay) bodies.AppendLine($"        {(async ? "await" : "return")} {protocol}.WriteReply(session, id, in reply);");
            else if (!async) bodies.AppendLine($"        return {LUMIN_TASK}.CompletedTask();");
            bodies.AppendLine("    }");
        }
        if (routes.Count == 0) return;
        ctx.AddSource("StandaloneRpcHandlers.g.cs", "#nullable enable\nnamespace LuminNet.Generated {\ninternal static class RpcHandlers {\n" +
            "    public static global::LuminNet.RpcService All { get; } = new global::LuminNet.RpcService(\n        " +
            string.Join(",\n        ", routes) + ");\n" + bodies + "}\n}\n");
    }

    private static bool CanConstructReply(ITypeSymbol reply) => reply is INamedTypeSymbol { IsReferenceType: true, IsAbstract: false } n &&
        n.InstanceConstructors.Any(c => c.DeclaredAccessibility == Accessibility.Public && c.Parameters.Length == 0) &&
        !n.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.RequiredMemberAttribute") &&
        !n.GetMembers().Any(m => m.DeclaringSyntaxReferences.Any(r => r.GetSyntax().ChildTokens().Any(t => t.ValueText == "required")));

    private static bool Accessible(INamedTypeSymbol container)
    {
        for (var t = container; t != null; t = t.ContainingType)
            if (t.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal) ||
                t.Arity != 0 || t.DeclaringSyntaxReferences.Any(r =>
                    r.GetSyntax() is TypeDeclarationSyntax decl && decl.Modifiers.Any(m => m.ValueText == "file"))) return false;
        return true;
    }

    private static string RefArgument(IParameterSymbol parameter, string variable) => parameter.RefKind switch
    {
        RefKind.In => "in " + variable,
        RefKind.Ref => "ref " + variable,
        RefKind.Out => "out " + variable,
        _ => variable
    };
}
