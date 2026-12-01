using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Formatting;

namespace LuminNet.CodeFixes;

[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(ProtocolDeclarationCodeFixProvider)), Shared]
public sealed class ProtocolDeclarationCodeFixProvider : CodeFixProvider
{
    public override ImmutableArray<string> FixableDiagnosticIds { get; } =
        ImmutableArray.Create("LUMIN001", "LUMIN003", "LUMIN007");

    public override FixAllProvider GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        if (root is null) return;

        foreach (var diagnostic in context.Diagnostics)
        {
            var token = root.FindToken(diagnostic.Location.SourceSpan.Start);
            if (diagnostic.Id == "LUMIN001" && token.Parent is TypeDeclarationSyntax type &&
                type.Identifier == token && type.Arity == 0 && type.Parent is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
            {
                var updated = type.AddModifiers(SyntaxFactory.Token(SyntaxKind.PartialKeyword));
                Register(context, diagnostic, "Make handler type partial", root, type, updated);
            }
            else if (token.Parent is MethodDeclarationSyntax method && method.Identifier == token)
            {
                var symbol = (await context.Document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false))
                    ?.GetDeclaredSymbol(method, context.CancellationToken);
                if (symbol is null || symbol.IsOverride || symbol.IsAbstract || symbol.IsVirtual ||
                    symbol.IsExtern || symbol.ExplicitInterfaceImplementations.Length != 0 ||
                    method.Modifiers.Any(SyntaxKind.PartialKeyword))
                    continue;

                if (diagnostic.Id == "LUMIN003" && !symbol.IsStatic && !ImplementsInterface(symbol))
                {
                    var updated = method.AddModifiers(SyntaxFactory.Token(SyntaxKind.StaticKeyword));
                    if (await HasNoDeclarationErrorsAsync(context.Document, root, method, updated, context.CancellationToken).ConfigureAwait(false) &&
                        !(await SymbolFinder.FindReferencesAsync(symbol, context.Document.Project.Solution, context.CancellationToken)
                            .ConfigureAwait(false)).Any(reference => reference.Locations.Any()))
                        Register(context, diagnostic, "Make protocol handler static", root, method, updated);
                }
                else if (diagnostic.Id == "LUMIN007")
                {
                    var updated = method.WithModifiers(UseInternalAccessibility(method.Modifiers));
                    if (await HasNoDeclarationErrorsAsync(context.Document, root, method, updated, context.CancellationToken).ConfigureAwait(false))
                        Register(context, diagnostic, "Make protocol handler internal", root, method, updated);
                }
            }
        }
    }

    private static bool ImplementsInterface(IMethodSymbol symbol) => symbol.ContainingType.AllInterfaces
        .SelectMany(i => i.GetMembers(symbol.Name))
        .Any(member => SymbolEqualityComparer.Default.Equals(symbol.ContainingType.FindImplementationForInterfaceMember(member), symbol));

    private static SyntaxTokenList UseInternalAccessibility(SyntaxTokenList modifiers)
    {
        var updated = modifiers;
        bool replaced = false;
        for (int i = 0; i < modifiers.Count; i++)
        {
            var token = modifiers[i];
            if (!token.IsKind(SyntaxKind.PrivateKeyword) && !token.IsKind(SyntaxKind.ProtectedKeyword))
                continue;
            if (!replaced)
            {
                updated = updated.Replace(token, SyntaxFactory.Token(token.LeadingTrivia, SyntaxKind.InternalKeyword, token.TrailingTrivia));
                replaced = true;
            }
            else
            {
                int index = updated.IndexOf(token.Kind());
                // Keep comments around the second half of a combined access modifier.
                var first = updated.First(t => t.IsKind(SyntaxKind.InternalKeyword));
                updated = updated.RemoveAt(index).Replace(first, first.WithTrailingTrivia(
                    first.TrailingTrivia.AddRange(token.LeadingTrivia).AddRange(token.TrailingTrivia)));
            }
        }
        return replaced ? updated : updated.Insert(0, SyntaxFactory.Token(SyntaxKind.InternalKeyword));
    }

    private static async Task<bool> HasNoDeclarationErrorsAsync(
        Document document, SyntaxNode root, MethodDeclarationSyntax original, MethodDeclarationSyntax updated, CancellationToken ct)
    {
        var annotation = new SyntaxAnnotation();
        var candidate = document.WithSyntaxRoot(root.ReplaceNode(original, updated.WithAdditionalAnnotations(annotation)));
        var candidateRoot = await candidate.GetSyntaxRootAsync(ct).ConfigureAwait(false);
        var candidateModel = await candidate.GetSemanticModelAsync(ct).ConfigureAwait(false);
        var declaration = candidateRoot!.GetAnnotatedNodes(annotation).Single();
        return !candidateModel!.GetDiagnostics(declaration.Span, ct).Any(d => d.Severity == DiagnosticSeverity.Error);
    }

    private static void Register(CodeFixContext context, Diagnostic diagnostic, string title, SyntaxNode root,
        SyntaxNode original, SyntaxNode updated)
    {
        context.RegisterCodeFix(CodeAction.Create(title, _ => Task.FromResult(context.Document.WithSyntaxRoot(
            root.ReplaceNode(original, updated.WithAdditionalAnnotations(Formatter.Annotation)))), diagnostic.Id), diagnostic);
    }
}
