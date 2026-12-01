using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using LuminNet.Protocol;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace LuminNetGenerator;

public sealed partial class LuminNetSourceGenerator
{
    private const string ServiceMarker = "LuminNet.IRpcService";
    private const string Writer = "global::LuminPack.Utility.LuminBufferWriter";
    private const string Span = "global::System.ReadOnlySpan<byte>";
    private const string Token = "global::System.Threading.CancellationToken";
    private static readonly DiagnosticDescriptor InvalidService = new("LUMIN013", "Invalid RPC service",
        "{0}", "LuminNet", DiagnosticSeverity.Error, true);

    private static void RegisterServices(IncrementalGeneratorInitializationContext context)
    {
        var services = context.SyntaxProvider.CreateSyntaxProvider(
            static (node, _) => node is InterfaceDeclarationSyntax { BaseList: not null },
            static (ctx, ct) =>
            {
                var decl = (InterfaceDeclarationSyntax)ctx.Node;
                var type = ctx.SemanticModel.GetDeclaredSymbol(decl, ct) as INamedTypeSymbol;
                if (type == null || !type.AllInterfaces.Any(i => i.ToDisplayString() == ServiceMarker)) return null;
                return type;
            }).Where(static type => type != null).Collect();
        context.RegisterSourceOutput(services, static (ctx, types) =>
        {
            var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            var codes = new Dictionary<int, string>();
            var bindings = new HashSet<string>(StringComparer.Ordinal);
            foreach (var type in types)
                if (type != null && seen.Add(type)) EmitService(ctx, type, codes, bindings);
        });
    }

    private sealed class Operation
    {
        internal readonly IMethodSymbol Method;
        internal readonly ImmutableArray<IParameterSymbol> Fields;
        internal readonly ITypeSymbol? Reply;
        internal readonly bool Async, WithSession;
        internal readonly int Code, ReplyCode;
        internal readonly string ClientMethod, CancellationName;
        internal readonly string Identity;

        internal Operation(INamedTypeSymbol service, IMethodSymbol method)
        {
            Method = method;
            var result = method.ReturnType as INamedTypeSymbol;
            Async = result != null && (result.ContainingNamespace.ToDisplayString(), result.Name) is
                ("LuminThread", "LuminTask") or ("System.Threading.Tasks", "Task" or "ValueTask");
            Reply = Async ? result!.TypeArguments.FirstOrDefault() : method.ReturnsVoid ? null : method.ReturnType;
            WithSession = method.Parameters.Length != 0 && Name(method.Parameters[0].Type) == SESSION;
            Fields = WithSession ? method.Parameters.RemoveAt(0) : method.Parameters;
            ClientMethod = method.Name.EndsWith("Async", StringComparison.Ordinal) ? method.Name : method.Name + "Async";
            CancellationName = "cancellationToken";
            while (Fields.Any(p => p.Name == CancellationName)) CancellationName += "_";
            Identity = Name(service) + "." + method.Name + "(" + string.Join(",", Fields.Select(p => Name(p.Type))) + ")->" +
                (Reply == null ? "void" : Name(Reply));
            Code = ProtocolHash.Message("service:" + Identity);
            ReplyCode = ProtocolHash.Response("service:" + Identity);
        }
    }

    private static string Name(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
    private static string Arg(IParameterSymbol p) => "@" + p.Name;

    // A positional record struct has a public value constructor and one readable
    // property for each stored field. Inspect the symbols rather than CLR padding.
    private static IMethodSymbol? RecordConstructor(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol { IsRecord: true, IsValueType: true } record) return null;
        var storage = record.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic).ToArray();
        if (storage.Length == 0 || storage.Any(f => f.AssociatedSymbol is not IPropertySymbol
            { GetMethod.DeclaredAccessibility: Accessibility.Public } || ScalarWidth(f.Type) == 0)) return null;
        var candidates = record.InstanceConstructors.Where(ctor => ctor.DeclaredAccessibility == Accessibility.Public &&
            ctor.Parameters.Length == storage.Length && ctor.Parameters.All(p => p.RefKind == RefKind.None &&
                storage.Any(f => f.AssociatedSymbol!.Name == p.Name && SymbolEqualityComparer.Default.Equals(f.Type, p.Type)))).Take(2).ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }

    private static string? FieldKind(ITypeSymbol type)
    {
        if (type.NullableAnnotation == NullableAnnotation.Annotated) return null;
        if (type.TypeKind == TypeKind.Enum) return "Scalar";
        if (type is IArrayTypeSymbol { Rank: 1, ElementType.SpecialType: SpecialType.System_Byte }) return "Bytes";
        switch (type.SpecialType)
        {
            case SpecialType.System_Boolean: return "Boolean";
            case SpecialType.System_String: return "Text";
            case SpecialType.System_Byte: case SpecialType.System_SByte:
            case SpecialType.System_Int16: case SpecialType.System_UInt16: case SpecialType.System_Char:
            case SpecialType.System_Int32: case SpecialType.System_UInt32:
            case SpecialType.System_Int64: case SpecialType.System_UInt64:
            case SpecialType.System_Single: case SpecialType.System_Double: return "Scalar";
        }
        if (RecordConstructor(type) != null) return "Record";
        return type.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "LuminPack.Attribute.LuminPackableAttribute")
            ? "Model" : null;
    }

    private static void EmitService(SourceProductionContext ctx, INamedTypeSymbol service, Dictionary<int, string> codes, HashSet<string> bindings)
    {
        bool valid = true;
        void Error(ISymbol symbol, string text)
        {
            valid = false;
            ctx.ReportDiagnostic(Diagnostic.Create(InvalidService, symbol.Locations.FirstOrDefault(), text));
        }
        if (service.ContainingType != null || service.Arity != 0 ||
            service.Interfaces.Any(i => i.ToDisplayString() != ServiceMarker) ||
            service.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is InterfaceDeclarationSyntax decl &&
                decl.Modifiers.Any(m => m.ValueText == "file")))
            Error(service, "Declare a top-level, non-generic service interface directly inheriting IRpcService.");

        var members = service.GetMembers();
        var operations = new List<Operation>();
        var clientSignatures = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in members)
        {
            if (member is not IMethodSymbol { MethodKind: MethodKind.Ordinary } method)
            {
                Error(member, "RPC services support ordinary methods.");
                continue;
            }
            var op = new Operation(service, method);
            if (!method.IsAbstract || method.IsStatic || method.Arity != 0 || method.ReturnsByRef || method.ReturnsByRefReadonly ||
                method.Parameters.Any(p => p.RefKind != RefKind.None || p.IsOptional || p.IsParams))
                Error(method, "Use an abstract instance method with required by-value parameters.");
            foreach (var field in op.Fields)
                if (FieldKind(field.Type) == null) Error(field, $"Unsupported RPC field '{field.Type}'. Use a scalar, string, byte[], enum, scalar record struct, or LuminPackable model.");
            if (op.Reply != null && FieldKind(op.Reply) == null) Error(method, $"Unsupported RPC return type '{method.ReturnType}'.");
            string signature = op.ClientMethod + "(" + string.Join(",", op.Fields.Select(p => Name(p.Type))
                .Concat(op.Reply == null ? Array.Empty<string>() : new[] { Token })) + ")";
            if (!clientSignatures.Add(signature)) Error(method, $"Duplicate generated client signature '{signature}'.");
            foreach (int code in op.Reply == null ? new[] { op.Code } : new[] { op.Code, op.ReplyCode })
            {
                if (codes.TryGetValue(code, out var prior)) Error(method, $"Wire operation collision between '{op.Identity}' and '{prior}'.");
                else codes.Add(code, op.Identity);
            }
            operations.Add(op);
        }
        if (operations.Count == 0) Error(service, "An RPC service needs at least one operation.");
        if (!valid) return;

        string shortName = service.Name.Length > 1 && service.Name[0] == 'I' && char.IsUpper(service.Name[1])
            ? service.Name.Substring(1) : service.Name;
        string binding = shortName + "Rpc";
        string access = service.DeclaredAccessibility == Accessibility.Public ? "public" : "internal";
        string extensions = service.Name + "SessionExtensions";
        if (service.ContainingNamespace.GetTypeMembers(binding).Length != 0 ||
            service.ContainingNamespace.GetTypeMembers(extensions).Length != 0 ||
            !bindings.Add(service.ContainingNamespace.ToDisplayString() + "." + binding))
        {
            Error(service, $"Service '{service.Name}' conflicts with another generated or declared binding type.");
            return;
        }
        var sb = new StringBuilder("#nullable enable\n#pragma warning disable CS0436\n");
        bool hasNamespace = !service.ContainingNamespace.IsGlobalNamespace;
        if (hasNamespace) sb.AppendLine($"namespace {service.ContainingNamespace.ToDisplayString()} {{");
        sb.AppendLine($"{access} static class {extensions} {{");
        sb.AppendLine($"    public static {binding}.Client @{shortName}(this {SESSION} session, string? route = null) => new {binding}.Client(session, route);");
        sb.AppendLine("}");
        sb.AppendLine($"{access} static class {binding} {{");
        sb.AppendLine($"    public static global::LuminNet.RpcService Bind({Name(service)} service) {{");
        sb.AppendLine("        if (service == null) throw new global::System.ArgumentNullException(nameof(service));");
        sb.AppendLine("        var adapter = new Adapter(service);");
        sb.AppendLine("        return new global::LuminNet.RpcService(" + string.Join(",\n", operations.Select((op, i) =>
            $"            ({op.Code}, (global::LuminNet.LuminNetDispatchHandler)adapter.Dispatch{i})")) + ");\n    }");
        sb.AppendLine("    public readonly struct Client {");
        sb.AppendLine($"        private readonly {SESSION} _session;\n        private readonly string? _route;");
        sb.AppendLine($"        internal Client({SESSION} session, string? route) {{ _session = session; _route = route; }}");
        for (int i = 0; i < operations.Count; i++) EmitClient(sb, operations[i], i);
        sb.AppendLine("    }");
        sb.AppendLine($"    private sealed class Adapter {{\n        private readonly {Name(service)} _service;");
        sb.AppendLine($"        internal Adapter({Name(service)} service) => _service = service;");
        for (int i = 0; i < operations.Count; i++) EmitServer(sb, operations[i], i);
        sb.AppendLine("    }");
        for (int i = 0; i < operations.Count; i++) EmitServiceCodec(sb, operations[i], i);
        sb.AppendLine("}");
        if (hasNamespace) sb.AppendLine("}");
        ctx.AddSource(service.ToDisplayString() + ".Rpc.g.cs", sb.ToString());
    }

    private static void EmitClient(StringBuilder sb, Operation op, int i)
    {
        var parameters = op.Fields.Select(p => $"{Name(p.Type)} {Arg(p)}").ToList();
        string type = LUMIN_TASK;
        string args = $"new Args{i} {{ " + string.Join(", ", op.Fields.Select((p, n) => $"F{n} = {Arg(p)}")) + " }";
        string send;
        if (op.Reply == null)
            send = $"{FRAME_W}.WriteMessageAsync<Args{i}, Codec{i}>(this._session.Stream, {op.Code}, {args}, this._route)";
        else
        {
            string reply = Name(op.Reply);
            parameters.Add($"{Token} {op.CancellationName} = default");
            type += "<" + reply + ">";
            send = $"this._session.Call<Args{i}, {reply}, Codec{i}, Codec{i}>({args}, {op.Code}, {op.ReplyCode}, this._route, {op.CancellationName})";
        }
        sb.AppendLine($"        public {type} @{op.ClientMethod}({string.Join(", ", parameters)}) => {send};");
    }

    private static void EmitServer(StringBuilder sb, Operation op, int i)
    {
        sb.AppendLine($"        internal {LUMIN_TASK} Dispatch{i}({SESSION} session, int code, int rpcId, {Span} payload) {{");
        sb.AppendLine($"            if (rpcId {(op.Reply == null ? "!=" : "==")} 0) throw new global::System.IO.InvalidDataException(\"Invalid service frame kind.\");");
        sb.AppendLine($"            Args{i} args = default;");
        sb.AppendLine($"            global::LuminNet.LuminNetCodec<Args{i}>.Read<Codec{i}>(payload, ref args);");
        if (op.Async)
        {
            sb.AppendLine($"            return Invoke{i}(session, rpcId, args);\n        }}");
            sb.AppendLine($"        private async {LUMIN_TASK} Invoke{i}({SESSION} session, int rpcId, Args{i} args) {{");
        }
        var arguments = op.Fields.Select((_, n) => $"args.F{n}").ToList();
        if (op.WithSession) arguments.Insert(0, "session");
        sb.AppendLine("            " + (op.Reply == null ? "" : "var reply = ") + (op.Async ? "await " : "") +
            $"_service.@{op.Method.Name}({string.Join(", ", arguments)});");
        if (op.Reply != null)
            sb.AppendLine($"            {(op.Async ? "await" : "return")} {FRAME_W}.WriteResponseAsync<{Name(op.Reply)}, Codec{i}>(session.Stream, {op.ReplyCode}, rpcId, reply);");
        else if (!op.Async) sb.AppendLine($"            return {LUMIN_TASK}.CompletedTask();");
        sb.AppendLine("        }");
    }

    private static void EmitServiceCodec(StringBuilder sb, Operation op, int i)
    {
        string request = "Args" + i;
        sb.AppendLine($"    private struct {request} {{");
        foreach (var pair in op.Fields.Select((field, n) => (field, n)))
            sb.AppendLine($"        public {Name(pair.field.Type)} F{pair.n};");
        sb.AppendLine("    }");
        var fields = op.Fields.Select((p, n) => (p.Type, "value.F" + n)).ToArray();
        string CodecInterface(string fieldType, bool fixedSize) =>
            $"global::LuminNet.{(fixedSize ? "IFixedRpcCodec" : "ILuminNetCodec")}<{fieldType}>";
        sb.AppendLine($"    private readonly struct Codec{i} : " +
            CodecInterface(request, fields.All(f => Width(f.Type) != 0)) +
            (op.Reply == null ? "" : ", " + CodecInterface(Name(op.Reply), Width(op.Reply) != 0)) + " {");
        EmitFieldsCodec(sb, request, fields, i);
        if (op.Reply != null) EmitFieldsCodec(sb, Name(op.Reply), new[] { (op.Reply, "value") }, i);
        sb.AppendLine("    }");
    }

    private static int Width(ITypeSymbol type) => RecordConstructor(type) is { } ctor
        ? ctor.Parameters.Sum(p => ScalarWidth(p.Type)) : ScalarWidth(type);

    private static int ScalarWidth(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol { EnumUnderlyingType: { } underlying }) type = underlying;
        return type.SpecialType switch
        {
            SpecialType.System_Boolean or SpecialType.System_Byte or SpecialType.System_SByte => 1,
            SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Char => 2,
            SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Single => 4,
            SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_Double => 8,
            _ => 0
        };
    }

    private static string ReadField(ITypeSymbol type)
    {
        string kind = FieldKind(type)!;
        return kind == "Scalar" ? $"reader.Scalar<{Name(type)}>()" : $"reader.{kind}()";
    }

    private static void EmitFieldsCodec(StringBuilder sb, string type, (ITypeSymbol Type, string Field)[] fields, int index, Func<string[], string>? construct = null)
    {
        var wireFields = fields.SelectMany(f => RecordConstructor(f.Type) is { } ctor
            ? ctor.Parameters.Select(p => (Type: p.Type, Field: f.Field + "." + Arg(p)))
            : new[] { f }).ToArray();
        if (fields.All(f => Width(f.Type) != 0))
        {
            sb.AppendLine($"        public int Size(in {type} value) => {fields.Sum(f => Width(f.Type))};");
            sb.AppendLine($"        public void Write({Writer} output, in {type} value) => global::LuminNet.RpcPayloadWriter.AppendFixed<{type}, Codec{index}>(output, in value);");
            sb.AppendLine($"        public void WriteFixed(global::System.Span<byte> bytes, in {type} value) {{");
            foreach (var (fieldType, field) in wireFields)
            {
                string scalar = fieldType.SpecialType == SpecialType.System_Boolean ? $"(byte)({field} ? 1 : 0)" : field;
                sb.AppendLine($"            global::LuminNet.RpcPayloadWriter.Scalar(ref bytes, {scalar});");
            }
        }
        else
        {
            sb.AppendLine($"        public void Write({Writer} output, in {type} value) {{");
            sb.AppendLine("            var writer = new global::LuminNet.RpcPayloadWriter(output);");
            foreach (var (fieldType, field) in wireFields)
            {
                string kind = FieldKind(fieldType)!;
                if (kind == "Model")
                {
                    sb.AppendLine("            { int start = writer.BeginBlock();");
                    sb.AppendLine($"              {SERIALIZER}.Serialize({field}, output); writer.EndBlock(start); }}");
                }
                else sb.AppendLine($"            writer.{kind}({field});");
            }
        }
        sb.AppendLine("        }");
        sb.AppendLine($"        public int Read({Span} input, ref {type} value) {{");
        sb.AppendLine("            var reader = new global::LuminNet.RpcPayloadReader(input);");
        var locals = construct == null ? Array.Empty<string>() : Enumerable.Range(0, fields.Length).Select(i => "field" + i).ToArray();
        for (int i = 0; i < fields.Length; i++)
        {
            var (fieldType, field) = fields[i];
            if (construct != null)
            {
                field = locals[i];
                sb.AppendLine($"            {Name(fieldType)} {field} = default!;");
            }
            string kind = FieldKind(fieldType)!;
            if (kind == "Model")
            {
                sb.AppendLine("            { var block = reader.Block();");
                string nullCheck = fieldType.IsValueType ? "" : $" || {field} is null";
                sb.AppendLine($"              if ({SERIALIZER}.Deserialize(block, ref {field}) != block.Length{nullCheck})");
                sb.AppendLine("                  throw new global::System.IO.InvalidDataException(\"Invalid RPC model.\"); }");
            }
            else if (RecordConstructor(fieldType) is { } ctor)
                sb.AppendLine($"            {field} = new {Name(fieldType)}({string.Join(", ", ctor.Parameters.Select(p => ReadField(p.Type)))});");
            else sb.AppendLine($"            {field} = {ReadField(fieldType)};");
        }
        if (construct != null) sb.AppendLine($"            value = {construct(locals)};");
        sb.AppendLine("            return input.Length - reader.Remaining;\n        }");
    }
}
