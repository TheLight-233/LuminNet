using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis.CSharp;

namespace LuminNetGenerator;

public sealed partial class LuminNetSourceGenerator
{
    private static string EmitCodec(List<string> types, string name)
    {
        var sb = new StringBuilder("#nullable enable\n");
        sb.AppendLine("#pragma warning disable CS0436 // Bind the facade generated in this assembly.");
        sb.AppendLine($"using LocalSerializer = {SERIALIZER};");
        sb.AppendLine("#pragma warning restore CS0436");
        sb.AppendLine("namespace LuminNet.Generated {");
        sb.Append($"    internal readonly struct {name} : ");
        sb.AppendLine(string.Join(", ", types.Select(t => $"global::LuminNet.ILuminNetCodec<{t}>")) + " {");
        foreach (string type in types)
        {
            sb.AppendLine($"        public void Write(global::LuminPack.Utility.LuminBufferWriter output, in {type} value) => LocalSerializer.Serialize(value, output);");
            sb.AppendLine($"        public int Read(global::System.ReadOnlySpan<byte> input, ref {type} value) => LocalSerializer.Deserialize(input, ref value);");
        }
        return sb.AppendLine("    }\n}").ToString();
    }

    private static string EmitDispatch(Dictionary<(string msgFqn, string? respFqn), ProtocolHandlerInfo> handlers, List<ClientRpcPair> pairs, Dictionary<string, string> codecs)
    {
        var sb = new StringBuilder("#nullable enable\nnamespace LuminNet.Generated {\n    public enum LuminNetOpCode {\n");
        var sorted = handlers.Values.OrderBy(h => h.MessageType, StringComparer.Ordinal)
            .ThenBy(h => h.ResponseType, StringComparer.Ordinal).ToList();
        var used = new HashSet<string>(StringComparer.Ordinal);
        var responses = new HashSet<string>(StringComparer.Ordinal);
        foreach (var h in sorted)
        {
            var name = h.ResponseType == null ? h.MessageShortName! : h.MessageShortName + "For" + h.ResponseShortName;
            sb.AppendLine($"        {UniqueName(name, used)} = {HandlerOp(h)},");
            if (h.ResponseType != null) responses.Add(h.ResponseShortName!);
        }
        foreach (var pair in pairs) responses.Add(pair.ResponseShortName);
        foreach (var name in responses.OrderBy(n => n, StringComparer.Ordinal))
            sb.AppendLine($"        {UniqueName("Res" + name, used)} = {RespOpCode(name)},");
        sb.AppendLine("    }\n    internal static class LuminNetDispatch {");
        EmitRouteLookup(sb, sorted);
        foreach (var h in sorted)
        {
            int op = HandlerOp(h);
            sb.AppendLine("        [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]");
            sb.AppendLine($"        private static {LUMIN_TASK} Decode{op}({SESSION} session, int rpcId, global::System.ReadOnlySpan<byte> payload) {{");
            sb.AppendLine($"            if (rpcId {(h.ResponseType == null ? "!=" : "==")} 0) return Unknown({op});");
            sb.AppendLine($"            var msg = global::LuminNet.LuminNetMessagePool<{h.MessageType}>.Rent();");
            string decode = $"global::LuminNet.LuminNetCodec<{h.MessageType}>.Read<{codecs[h.MessageType!]}>(payload, ref msg);";
            if (h.IsMessageStruct)
                sb.AppendLine($"            {decode}");
            else
            {
                sb.AppendLine("            var rented = msg;");
                sb.AppendLine($"            try {{ {decode} }}");
                sb.AppendLine($"            catch {{ global::LuminNet.LuminNetMessagePool<{h.MessageType}>.Return(rented); throw; }}");
                sb.AppendLine($"            if (!global::System.Object.ReferenceEquals(rented, msg)) global::LuminNet.LuminNetMessagePool<{h.MessageType}>.Return(rented);");
            }
            sb.AppendLine($"            return Invoke{op}(session, msg, rpcId);");
            sb.AppendLine("        }");
        }
        foreach (var h in sorted) EmitInvocation(sb, h, codecs);
        return sb.AppendLine("    }\n}").ToString();
    }

    // The wire hash stays stable. This finalizer spreads related protocol names over the
    // generated buckets. Each bucket is sorted, including pathological collision sets.
    private static int Bucket(int op, int mask)
    {
        uint x = unchecked((uint)op * 0x9E3779B1u);
        return (int)((x ^ (x >> 16)) & (uint)mask);
    }

    private static void EmitRouteLookup(StringBuilder sb, List<ProtocolHandlerInfo> handlers)
    {
        const int smallProtocol = 8;
        sb.AppendLine($"        private static {LUMIN_TASK} Unknown(int op) => throw new global::System.IO.InvalidDataException($\"Unknown opcode or frame kind: {{op}}.\");");
        string signature = $"        public static {LUMIN_TASK} Dispatch({SESSION} session, int opCode, int rpcId, global::System.ReadOnlySpan<byte> payload)";
        if (handlers.Count <= smallProtocol)
        {
            sb.AppendLine(signature + " { switch (opCode) {");
            foreach (var h in handlers)
                sb.AppendLine($"            case {HandlerOp(h)}: return Decode{HandlerOp(h)}(session, rpcId, payload);");
            sb.AppendLine("            default: return Unknown(opCode); } }");
            return;
        }

        int buckets = 1;
        while (buckets < handlers.Count) buckets <<= 1;
        var slots = handlers.Select(HandlerOp).OrderBy(op => Bucket(op, buckets - 1)).ThenBy(op => op).ToArray();
        var offsets = new int[buckets + 1];
        foreach (int op in slots) offsets[Bucket(op, buckets - 1) + 1]++;
        for (int i = 1; i < offsets.Length; i++) offsets[i] += offsets[i - 1];
        sb.AppendLine($"        private delegate {LUMIN_TASK} Route({SESSION} session, int rpcId, global::System.ReadOnlySpan<byte> payload);");
        sb.AppendLine($"        private static readonly int[] Offsets = new int[] {{ {string.Join(", ", offsets)} }};");
        sb.AppendLine($"        private static readonly int[] Keys = new int[] {{ {string.Join(", ", slots)} }};");
        sb.AppendLine("        private static readonly Route[] Routes = BuildRoutes();");
        sb.AppendLine("        private static Route[] BuildRoutes() { var routes = new Route[Keys.Length];");
        const int pageSize = 64;
        for (int i = 0; i < slots.Length; i += pageSize) sb.AppendLine($"            Bind{i}(routes);");
        sb.AppendLine("            return routes; }");
        for (int page = 0; page < slots.Length; page += pageSize)
        {
            sb.AppendLine($"        private static void Bind{page}(Route[] routes) {{");
            for (int i = page; i < Math.Min(slots.Length, page + pageSize); i++)
                sb.AppendLine($"            routes[{i}] = new Route(Decode{slots[i]});");
            sb.AppendLine("        }");
        }
        sb.AppendLine(signature + " {");
        sb.AppendLine("            uint x = unchecked((uint)opCode * 0x9E3779B1u);");
        sb.AppendLine($"            int bucket = (int)((x ^ (x >> 16)) & {buckets - 1}u);");
        sb.AppendLine("            int lo = Offsets[bucket], hi = Offsets[bucket + 1] - 1;");
        sb.AppendLine("            while (lo <= hi) {");
        sb.AppendLine("                int mid = lo + ((hi - lo) >> 1), key = Keys[mid];");
        sb.AppendLine("                if (key == opCode) return Routes[mid](session, rpcId, payload);");
        sb.AppendLine("                if (key < opCode) lo = mid + 1; else hi = mid - 1;");
        sb.AppendLine("            }");
        sb.AppendLine("            return Unknown(opCode); }");
    }

    private static void EmitInvocation(StringBuilder sb, ProtocolHandlerInfo h, Dictionary<string, string> codecs)
    {
        string msg = h.MessageType!;
        string? resp = h.ResponseType;
        bool syncMessage = resp == null && h.IsVoidSync;
        sb.AppendLine($"        private static {(syncMessage ? "" : "async ")}{LUMIN_TASK} Invoke{HandlerOp(h)}({SESSION} session, {msg} msg, int rpcId) {{");
        if (h.MessageIsRef && !h.IsMessageStruct) sb.AppendLine("            var rentedMessage = msg;");
        sb.AppendLine("            try {");
        if (resp != null)
        {
            sb.AppendLine($"                var response = global::LuminNet.LuminNetMessagePool<{resp}>.RentResponse();");
            if (h.ResponseIsRef && !h.IsResponseStruct) sb.AppendLine("                var rentedResponse = response;");
            sb.AppendLine("                try {");
        }
        var args = (h.SessionIsRef ? "ref " : "") + "session, " + (h.MessageIsRef ? "ref " : "") + "msg";
        if (resp != null) args += ", " + (h.ResponseIsRef ? "ref " : "") + "response";
        sb.AppendLine($"                    {(h.IsVoidSync ? "" : "await ")}{h.FullyQualifiedName}.{h.MethodName ?? "Handle"}({args});");
        if (resp != null)
        {
            sb.AppendLine($"                    await {FRAME_W}.WriteResponseAsync<{resp}, {codecs[resp]}>(session.Stream, {RespOpCode(h.ResponseShortName!)}, rpcId, response);");
            sb.AppendLine($"                }} finally {{ global::LuminNet.LuminNetMessagePool<{resp}>.ReturnResponse({(h.ResponseIsRef && !h.IsResponseStruct ? "rentedResponse" : "response")}); }}");
        }
        if (syncMessage) sb.AppendLine($"                return {LUMIN_TASK}.CompletedTask();");
        sb.AppendLine($"            }} finally {{ global::LuminNet.LuminNetMessagePool<{msg}>.Return({(h.MessageIsRef && !h.IsMessageStruct ? "rentedMessage" : "msg")}); }}");
        sb.AppendLine("        }");
    }

    private static int HandlerOp(ProtocolHandlerInfo h) => h.ResponseType == null
        ? MsgOpCode(h.MessageShortName!) : RpcOpCode(h.MessageShortName!, h.ResponseShortName!);

    private static bool ValidateOpCodes(Microsoft.CodeAnalysis.SourceProductionContext ctx,
        IEnumerable<ProtocolHandlerInfo> handlers, List<ClientMessageInfo> messages, List<ClientRpcPair> pairs)
    {
        var owners = new Dictionary<int, string>();
        bool valid = true;
        void Claim(int op, string contract, Microsoft.CodeAnalysis.Location? location = null)
        {
            if (owners.TryGetValue(op, out var existing) && existing != contract)
            {
                ctx.ReportDiagnostic(Microsoft.CodeAnalysis.Diagnostic.Create(DiagnosticDescriptors.OpCodeCollision,
                    location ?? Microsoft.CodeAnalysis.Location.None, existing, contract, op));
                valid = false;
            }
            else owners[op] = contract;
        }
        foreach (var h in handlers)
        {
            Claim(HandlerOp(h), h.MessageType + (h.ResponseType == null ? "" : " → " + h.ResponseType), h.Location);
            if (h.ResponseType != null) Claim(RespOpCode(h.ResponseShortName!), "← " + h.ResponseType, h.Location);
        }
        foreach (var m in messages) Claim(MsgOpCode(m.ShortName), m.TypeFqn);
        foreach (var p in pairs)
        {
            Claim(RpcOpCode(p.MessageShortName, p.ResponseShortName), p.MessageTypeFqn + " → " + p.ResponseTypeFqn);
            Claim(RespOpCode(p.ResponseShortName), "← " + p.ResponseTypeFqn);
        }
        return valid;
    }

    private static string Literal(string? value) => value == null ? "null" : SymbolDisplay.FormatLiteral(value, true);

    private static string EmitSendExtension(List<ClientMessageInfo> messages, List<ClientRpcPair> pairs, Dictionary<string, string> codecs)
    {
        var sb = new StringBuilder("#nullable enable\nnamespace LuminNet.Generated {\n    public static class LuminNetSendExtension {\n");
        foreach (var m in messages)
        {
            string method = "Send" + m.ShortName;
            string key = Literal(m.TargetServer ?? m.DefaultTargetServer);
            sb.AppendLine($"        public static {LUMIN_TASK} {method}(this {SESSION} session, {m.TypeFqn} message)");
            sb.AppendLine($"            => {FRAME_W}.WriteMessageAsync<{m.TypeFqn}, {codecs[m.TypeFqn]}>(session.Stream, {MsgOpCode(m.ShortName)}, message, {key});");
            EmitFields(sb, m, method, null);
        }
        foreach (var p in pairs)
        {
            string method = $"Send{p.MessageShortName}For{p.ResponseShortName}";
            string ret = $"{LUMIN_TASK}<{p.ResponseTypeFqn}>";
            string args = $"{RpcOpCode(p.MessageShortName, p.ResponseShortName)}, {RespOpCode(p.ResponseShortName)}, {Literal(p.TargetServer)}";
            string send = $"session.SendRpc<{p.MessageTypeFqn}, {p.ResponseTypeFqn}, {codecs[p.MessageTypeFqn]}, {codecs[p.ResponseTypeFqn]}>";
            sb.AppendLine($"        public static {ret} {method}(this {SESSION} session, {p.MessageTypeFqn} message) => {send}(message, {args});");
            sb.AppendLine($"        public static {ret} {method}(this {SESSION} session, {p.MessageTypeFqn} message, {p.ResponseTypeFqn} reuse) => {send}(message, {args}, reuse);");
            foreach (var m in messages.Where(m => m.TypeFqn == p.MessageTypeFqn)) EmitFields(sb, m, method, p.ResponseTypeFqn);
        }
        return sb.AppendLine("    }\n}").ToString();
    }

    private static void EmitFields(StringBuilder sb, ClientMessageInfo m, string method, string? response)
    {
        if (m.Members.Length == 0) return;
        string parameters = string.Join(", ", m.Members.Select(f => $"{f.TypeFqn} @{LowerFirst(f.Name)}"));
        string ret = response == null ? LUMIN_TASK : $"{LUMIN_TASK}<{response}>";
        sb.AppendLine($"        public static async {ret} {method}(this {SESSION} session, {parameters}) {{");
        sb.AppendLine($"            var __msg = global::LuminNet.LuminNetMessagePool<{m.TypeFqn}>.Rent();");
        sb.AppendLine("            try {");
        foreach (var member in m.Members) sb.AppendLine($"                __msg.@{member.Name} = @{LowerFirst(member.Name)};");
        sb.AppendLine($"                {(response == null ? "" : "return ")}await {method}(session, __msg);");
        sb.AppendLine($"            }} finally {{ global::LuminNet.LuminNetMessagePool<{m.TypeFqn}>.Return(__msg); }}");
        sb.AppendLine("        }");
    }
}