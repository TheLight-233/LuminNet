using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;
using static LuminNet.Tests.CompilerTestHost;

namespace LuminNet.Tests.Generator;

public sealed class GeneratorTests
{
    [Theory]
    [InlineData("LUMIN003", "Handle", "public class H { public void Handle(Sum r, ref int value) { } }")]
    [InlineData("LUMIN007", "Handle", "class H { private static int Handle(Sum r) => 1; }")]
    [InlineData("LUMIN015", "Handle", "class H { public static long Handle(Sum r) => 1; }")]
    [InlineData("LUMIN015", "Handle", "class H { public static void Handle(Sum r, int reply) { } }")]
    [InlineData("LUMIN015", "r", "class H { public static int Handle(int id, Sum r) => id; }")]
    [InlineData("LUMIN015", "Handle", "class H<T> { public static int Handle(Sum r) => 1; }")]
    [InlineData("LUMIN016", "Handle", "class H { public static int Handle(Sum r) => 1; } class Other { public static int Handle(Sum r) => 2; }")]
    [InlineData("LUMIN016", "Calculate", "class H { public static int Handle(Sum r) => 1; } static class MathHandler { public static int Calculate(Sum r) => 2; }")]
    [InlineData("LUMIN015", "Calculate", "static class MathHandlers { public static long Calculate(Sum r) => 1; }")]
    public void InvalidStandaloneHandlersReportAtSource(string id, string identifier, string handler)
    {
        var tree = CSharpSyntaxTree.ParseText(Header + "\npublic struct Sum : IRpc<int> { public int Value; }\n" + handler);
        var result = Run(CSharpCompilation.Create("InvalidStandalone", [tree], References));
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(id, diagnostic.Id);
        Assert.Equal(identifier, tree.GetText().ToString(diagnostic.Location.SourceSpan));
        if (identifier == "Calculate") Assert.Contains(identifier, diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void BusinessMethodNamesBindOnlyInStaticHandlerClasses()
    {
        var tree = CSharpSyntaxTree.ParseText(Header + """

            public struct Query : IRpc<int> { }
            static partial class OrdersHandler { }
            partial class OrdersHandler
            {
                public static int GetTotal(Query q) => Validate(q);
                private static int Validate(Query q) => 1;
                internal static int Calculate(Query q) => 2;
                public static int ReadLocal(this Query q) => 3;
            }
            static class Orders { public static int Calculate(Query q) => 4; }
            class OtherHandler { public static int Calculate(Query q) => 5; }
            """);
        var result = Run(CSharpCompilation.Create("NamedHandlers", [tree], References));
        Assert.Empty(result.Diagnostics);
        var generated = Assert.Single(Assert.Single(result.Results).GeneratedSources, s => s.HintName == "StandaloneRpcHandlers.g.cs");
        Assert.Contains("global::OrdersHandler.@GetTotal(request)", generated.SourceText.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("LUMIN015", "class H { public static int Handle(Notice msg) => 1; }")]
    [InlineData("LUMIN015", "class H { public static void Handle(Notice msg, Reply reply) { } }")]
    [InlineData("LUMIN016", "class H { public static void Handle(Notice msg) { } } class Other { public static void Handle(Notice msg) { } }")]
    public void OneWayHandlersReportIncompatibleRepliesAndDuplicateRoutes(string id, string handlers)
    {
        var tree = CSharpSyntaxTree.ParseText(Header + "\npublic struct Notice : IMessage { }\n" + handlers);
        var result = Run(CSharpCompilation.Create("InvalidMessage", [tree], References));
        Assert.Equal(id, Assert.Single(result.Diagnostics).Id);
    }

    [Theory]
    [InlineData("public class Query : IRpc<int>, IRpc<long> { }")]
    [InlineData("public class Query : IRpc<int> { public object Field; }")]
    [InlineData("public class Query : IRpc<object> { }")]
    [InlineData("[LuminNetAutoSwitching(\"\")] public class Query : IMessage { }")]
    [InlineData("public struct Query : IRpc<int> { } public struct QueryRequest : IRpc<int> { }")]
    public void InvalidRequestReportsProtocolDiagnosticWithoutGeneratingBrokenDispatch(string declaration)
    {
        var tree = CSharpSyntaxTree.ParseText(Header + "\n" + declaration +
            "\nclass H { public static int Handle(Query request) => 1; }");
        var result = Run(CSharpCompilation.Create("InvalidRequest", [tree], References));
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("LUMIN014", diagnostic.Id);
        Assert.True(diagnostic.Location.IsInSource);
        if (!declaration.Contains("QueryRequest", StringComparison.Ordinal))
            Assert.DoesNotContain(Assert.Single(result.Results).GeneratedSources, s => s.HintName == "StandaloneRpcHandlers.g.cs");
    }

    [Theory]
    [InlineData("int Bad(ref int x);")]
    [InlineData("int Bad(object x);")]
    [InlineData("int Bad<T>(T x);")]
    [InlineData("int Value { get; }")]
    [InlineData("int Ping(int x); int PingAsync(int x);")]
    public void ReportsInvalidServiceContractAtDeclaration(string member)
    {
        var tree = CSharpSyntaxTree.ParseText(Header + "\npublic interface IWorld : IRpcService { " + member + " }");
        var result = Run(CSharpCompilation.Create("InvalidService", [tree], References));
        Assert.Contains(result.Diagnostics, d => d.Id == "LUMIN013" && d.Location.IsInSource);
    }

    [Theory]
    [InlineData("LUMIN001", "[LuminProtocol(typeof(Request))] public class Service { }")]
    [InlineData("LUMIN002", "[LuminProtocol(typeof(Request))] public partial class Service { }")]
    [InlineData("LUMIN003", "public class Service { [LuminProtocol(typeof(Request))] public void Handle(Session s, Request r) { } }")]
    [InlineData("LUMIN004", "public class Service { [LuminProtocol(typeof(Request))] public static int Handle(Session s, Request r) => 0; }")]
    [InlineData("LUMIN005", "public class Service { [LuminProtocol(typeof(Request))] public static void Handle(Session s, Reply r) { } }")]
    [InlineData("LUMIN006", "public class Service { [LuminProtocol(typeof(Request))] public static void Handle(object s, Request r) { } }")]
    [InlineData("LUMIN007", "public class Service { [LuminProtocol(typeof(Request))] private static void Handle(Session s, Request r) { } }")]
    [InlineData("LUMIN008", "public class Service { [LuminProtocol(typeof(Request))] public static void A(Session s, Request r) { } [LuminProtocol(typeof(Request))] public static void B(Session s, Request r) { } }")]
    [InlineData("LUMIN009", "public class Service { [LuminProtocol(typeof(Request), typeof(Request))] public static void Handle(Session s, Request r, Request reply) { } }")]
    [InlineData("LUMIN010", "namespace A { public class Wire { } } namespace B { public class Wire { } } public class Service { [LuminProtocol(typeof(A.Wire))] public static void A(Session s, A.Wire r) { } [LuminProtocol(typeof(B.Wire))] public static void B(Session s, B.Wire r) { } }")]
    [InlineData("LUMIN011", "public class Service { [LuminProtocol(typeof(Request))] public static void Handle<T>(Session s, Request r) { } }")]
    [InlineData("LUMIN012", "public class Outer { [LuminProtocol(typeof(Request))] public partial class Service { } }")]
    public void ReportsProtocolDiagnosticsAtSource(string id, string source)
    {
        var result = Run(CSharpCompilation.Create("DiagnosticTests", [CSharpSyntaxTree.ParseText(Header + "\n" + source)],
            References, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)));
        Assert.Contains(result.Diagnostics, d => d.Id == id && d.Location.IsInSource && d.Severity == DiagnosticSeverity.Error);
    }

    [Theory]
    [InlineData(8, false)]
    [InlineData(9, true)]
    [InlineData(65, true)]
    public void GeneratesAllRoutesAcrossDispatchAndCodecThresholds(int count, bool bucketed)
    {
        string input = Header + "\n" + string.Join("\n", Enumerable.Range(0, count).Select(i =>
            $"public struct Message{i} {{ }} public class Handler{i} {{ [LuminProtocol(typeof(Message{i}))] public static void Run(Session s, Message{i} m) {{ }} }}"));
        var result = Run(CSharpCompilation.Create("Routes", [CSharpSyntaxTree.ParseText(input)], References));
        Assert.Empty(result.Diagnostics);
        var generated = Assert.Single(result.Results).GeneratedSources;
        string dispatch = Assert.Single(generated, f => f.HintName == "LuminNetDispatch.g.cs").SourceText.ToString();
        Assert.Equal(bucketed, dispatch.Contains("private static readonly int[] Offsets", StringComparison.Ordinal));
        for (int i = 0; i < count; i++) Assert.Contains($"global::Handler{i}.Run(", dispatch, StringComparison.Ordinal);
        Assert.Equal((count + 63) / 64, generated.Count(f => f.HintName.StartsWith("ProtocolCodec", StringComparison.Ordinal)));
    }
}
