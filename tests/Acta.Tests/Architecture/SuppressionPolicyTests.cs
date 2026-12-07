using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Acta.Tests.Architecture;

/// <summary>
/// Mechanically enforces <c>CONTRIBUTING.md</c>'s suppression and safety policy across <c>src/</c>: no
/// <c>[SuppressMessage]</c> attributes, no <c>#pragma warning disable</c> directives, and no <c>unsafe</c>
/// code in shipped sources. Checked via the Roslyn AST so code-generator string literals and HTTP CSP headers
/// never produce false positives.
/// </summary>
public sealed class SuppressionPolicyTests
{
    [Fact]
    public void Shipped_sources_contain_no_suppress_message_pragma_disable_or_unsafe()
    {
        var ct = TestContext.Current.CancellationToken;
        var violations = new List<string>();
        var filesChecked = 0;

        foreach (var (path, relative) in ShippedCode.SourceFiles("*.cs"))
        {
            filesChecked++;
            var root = CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: path, cancellationToken: ct).GetCompilationUnitRoot(ct);

            foreach (var attr in root.DescendantNodes().OfType<AttributeSyntax>())
            {
                var name = attr.Name.ToString();
                var last = name.LastIndexOf('.');
                var simple = last >= 0 ? name[(last + 1)..] : name;
                if (simple is "SuppressMessage" or "SuppressMessageAttribute")
                {
                    var line = attr.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    violations.Add($"{relative}({line}): [SuppressMessage] attribute is banned in src/");
                }
            }

            foreach (
                var pragma in root.DescendantTrivia(descendIntoTrivia: true).Where(t => t.IsKind(SyntaxKind.PragmaWarningDirectiveTrivia))
            )
            {
                if (
                    pragma.GetStructure() is PragmaWarningDirectiveTriviaSyntax directive
                    && directive.DisableOrRestoreKeyword.IsKind(SyntaxKind.DisableKeyword)
                )
                {
                    var line = pragma.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    violations.Add($"{relative}({line}): #pragma warning disable is banned in src/");
                }
            }

            foreach (var token in root.DescendantTokens())
            {
                if (token.IsKind(SyntaxKind.UnsafeKeyword))
                {
                    var line = token.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    violations.Add($"{relative}({line}): unsafe keyword is banned in src/");
                }
            }
        }

        Assert.True(filesChecked > 500, $"Expected > 500 C# source files under src/; inspected {filesChecked}.");
        ArchitectureAssert.NoViolations(
            violations,
            "Fix the analyzer finding or configure the ruling in .editorconfig rather than suppressing at the site (CONTRIBUTING.md)."
        );
    }
}
