using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Acta.Tests.Context;

/// <summary>
/// One statement of a handler that holds <c>ctx</c> and <c>ct</c>, compiled against Acta beside
/// <c>declarations</c>: the method the first call to <c>method</c> bound, and the errors and
/// nullable warnings (CS86xx) a caller's build would show.
/// </summary>
internal static class ContextSnippet
{
    public static (IMethodSymbol? Bound, string[] Diagnostics) Compile(string statement, string method, string declarations = "")
    {
        var source = $$"""
            #nullable enable
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Acta;

            namespace ShapeTests;

            {{declarations}}

            public static class Handler
            {
                public static async Task Run(JobContext ctx, CancellationToken ct)
                {
                    {{statement}}
                }
            }
            """;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Append(typeof(JobContext).Assembly.Location)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => MetadataReference.CreateFromFile(path));
        var tree = CSharpSyntaxTree.ParseText(source);
        var compilation = CSharpCompilation.Create(
            "ShapeTests",
            [tree],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        var call = tree.GetRoot()
            .DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .First(i => i.Expression is MemberAccessExpressionSyntax access && access.Name.Identifier.ValueText == method);
        var bound = compilation.GetSemanticModel(tree).GetSymbolInfo(call).Symbol as IMethodSymbol;
        var diagnostics = compilation
            .GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error || d.Id.StartsWith("CS86", StringComparison.Ordinal))
            .Select(d => d.Id)
            .Distinct()
            .ToArray();
        return (bound, diagnostics);
    }
}
