using LuminNetGenerator;
using LuminThread;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace LuminNet.Tests;

internal static class CompilerTestHost
{
    internal const string Header = """
        using LuminNet;
        using LuminNet.Attribute;
        using LuminThread;
        public class Request { }
        public class Reply { }
        """;

    internal static readonly MetadataReference[] References =
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
        .Append(typeof(Session).Assembly.Location).Append(typeof(LuminTask).Assembly.Location)
        .Distinct(StringComparer.OrdinalIgnoreCase).Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToArray();

    internal static GeneratorDriverRunResult Run(Compilation compilation)
    {
        var options = (CSharpParseOptions)compilation.SyntaxTrees.First().Options;
        return CSharpGeneratorDriver.Create([new LuminNetSourceGenerator().AsSourceGenerator()], parseOptions: options)
            .RunGenerators(compilation).GetRunResult();
    }
}
