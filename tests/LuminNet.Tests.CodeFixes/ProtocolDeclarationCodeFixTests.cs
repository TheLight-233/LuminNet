using LuminNet.CodeFixes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Xunit;
using static LuminNet.Tests.CompilerTestHost;

namespace LuminNet.Tests.CodeFixes;

public sealed class ProtocolDeclarationCodeFixTests
{
    [Theory]
    [InlineData("LUMIN001", "[LuminProtocol(typeof(Request))] public class Service { public static partial LuminTask Handle(Session s, Request r) => LuminTask.CompletedTask(); }", "partial class Service")]
    [InlineData("LUMIN003", "public class Service { [LuminProtocol(typeof(Request))] public void Handle(Session s, Request r) { } }", "public static void Handle")]
    [InlineData("LUMIN007", "public class Service { [LuminProtocol(typeof(Request))] private /* keep */ protected static void Handle(Session s, Request r) { } }", "internal")]
    [InlineData("LUMIN003", "public struct Ping : IRpc<int> { } class H { public int Handle(Ping request) => 1; }", "public static int Handle")]
    [InlineData("LUMIN007", "public struct Ping : IRpc<int> { } class H { private /* keep */ static int Handle(Ping request) => 1; }", "internal")]
    public async Task CodeFixClearsGeneratorDiagnostic(string id, string source, string expected)
    {
        using var workspace = new AdhocWorkspace();
        var document = CreateDocument(workspace, source);
        var fix = Assert.Single(await GetActions(document, id));
        var operations = await fix.GetOperationsAsync(default);
        var updated = Assert.Single(operations.OfType<ApplyChangesOperation>()).ChangedSolution.GetDocument(document.Id)!;
        var node = (await updated.GetSyntaxRootAsync())!;
        Assert.Contains(expected, node.ToFullString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Run((await updated.Project.GetCompilationAsync())!).Diagnostics, d => d.Id.StartsWith("LUMIN", StringComparison.Ordinal));
        if (id == "LUMIN007") Assert.Contains("/* keep */", node.ToFullString(), StringComparison.Ordinal);
        Assert.NotNull(new ProtocolDeclarationCodeFixProvider().GetFixAllProvider());
    }

    [Theory]
    [InlineData("private int _count; [LuminProtocol(typeof(Request))] public void Handle(Session s, Request r) => _count++;")]
    [InlineData("public void Call(Session s) => Handle(s, new Request()); [LuminProtocol(typeof(Request))] public void Handle(Session s, Request r) { }")]
    public async Task StaticFixPreservesInstanceSemantics(string body)
    {
        using var workspace = new AdhocWorkspace();
        Assert.Empty(await GetActions(CreateDocument(workspace, "public class Service { " + body + " }"), "LUMIN003"));
    }

    [Fact]
    public async Task FixAllUpdatesEveryMatchingDeclarationInTheDocument()
    {
        using var workspace = new AdhocWorkspace();
        var document = CreateDocument(workspace, """
            public class Service
            {
                [LuminProtocol(typeof(Request))]
                private static void ReceiveRequest(Session session, Request request) { }
                [LuminProtocol(typeof(Reply))]
                private static void ReceiveReply(Session session, Reply reply) { }
            }
            """);
        var provider = new ProtocolDeclarationCodeFixProvider();
        var context = new FixAllContext(document, provider, FixAllScope.Document, "LUMIN007", ["LUMIN007"],
            new GeneratorDiagnostics(), default);
        var fix = await provider.GetFixAllProvider().GetFixAsync(context);
        Assert.NotNull(fix);
        var operations = await fix.GetOperationsAsync(default);
        var updated = Assert.Single(operations.OfType<ApplyChangesOperation>()).ChangedSolution.GetDocument(document.Id)!;
        var methods = (await updated.GetSyntaxRootAsync())!.DescendantNodes().OfType<MethodDeclarationSyntax>().ToArray();
        Assert.Equal(2, methods.Length);
        Assert.All(methods, method => Assert.Contains(method.Modifiers, token => token.IsKind(SyntaxKind.InternalKeyword)));
        Assert.Empty(Run((await updated.Project.GetCompilationAsync())!).Diagnostics);
    }

    private static Document CreateDocument(AdhocWorkspace workspace, string source) =>
        workspace.AddProject(ProjectInfo.Create(ProjectId.CreateNewId(), VersionStamp.Create(), "CodeFixTest", "CodeFixTest",
                LanguageNames.CSharp, metadataReferences: References,
                compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)))
            .AddDocument("Handlers.cs", SourceText.From(Header + "\n" + source));

    private static async Task<List<CodeAction>> GetActions(Document document, string id)
    {
        var diagnostic = Assert.Single(Run((await document.Project.GetCompilationAsync())!).Diagnostics, d => d.Id == id);
        var actions = new List<CodeAction>();
        await new ProtocolDeclarationCodeFixProvider().RegisterCodeFixesAsync(
            new CodeFixContext(document, diagnostic, (action, _) => actions.Add(action), default));
        return actions;
    }

    private sealed class GeneratorDiagnostics : FixAllContext.DiagnosticProvider
    {
        public override async Task<IEnumerable<Diagnostic>> GetDocumentDiagnosticsAsync(Document document, CancellationToken ct)
        {
            var tree = await document.GetSyntaxTreeAsync(ct);
            return (await GetAllDiagnosticsAsync(document.Project, ct)).Where(d => d.Location.SourceTree == tree);
        }

        public override Task<IEnumerable<Diagnostic>> GetProjectDiagnosticsAsync(Project project, CancellationToken ct)
            => Task.FromResult(Enumerable.Empty<Diagnostic>());

        public override async Task<IEnumerable<Diagnostic>> GetAllDiagnosticsAsync(Project project, CancellationToken ct)
            => Run((await project.GetCompilationAsync(ct))!).Diagnostics;
    }
}
