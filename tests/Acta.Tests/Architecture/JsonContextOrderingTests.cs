using Acta.Tests.Conformance.Testing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Acta.Tests.Architecture;

/// <summary>
/// Holds every <c>[JsonSerializable(typeof(...))]</c> context across <c>src/</c> and <c>tools/</c> to one canonical
/// alphabetical order (<see cref="StringComparer.OrdinalIgnoreCase"/>, ordinal tie-break) with no duplicate entries,
/// so parallel additions never churn or duplicate source-generated JSON metadata.
/// </summary>
public sealed class JsonContextOrderingTests
{
    private static readonly string[] Roots = ["src", "tools"];

    [Fact]
    public void Json_serializable_attributes_are_sorted_alphabetically_without_duplicates()
    {
        var ct = TestContext.Current.CancellationToken;
        var repoRoot = IntegrationConfig.FindRepoRoot();
        var violations = new List<string>();
        var contextsChecked = 0;

        foreach (var root in Roots)
        {
            var dir = Path.Combine(repoRoot, root);
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
                if (relative.Contains("/obj/", StringComparison.Ordinal) || relative.Contains("/bin/", StringComparison.Ordinal))
                {
                    continue;
                }

                var text = File.ReadAllText(file);
                if (!text.Contains("JsonSerializable", StringComparison.Ordinal))
                {
                    continue;
                }

                var rootNode = CSharpSyntaxTree.ParseText(text, path: file, cancellationToken: ct).GetCompilationUnitRoot(ct);
                foreach (var typeDecl in rootNode.DescendantNodes().OfType<TypeDeclarationSyntax>())
                {
                    var typeNames = typeDecl
                        .AttributeLists.SelectMany(list => list.Attributes)
                        .Where(IsJsonSerializableAttribute)
                        .Select(ExtractTypeArgument)
                        .Where(name => name is not null)
                        .Select(name => name!)
                        .ToList();

                    if (typeNames.Count == 0)
                    {
                        continue;
                    }

                    contextsChecked++;
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var name in typeNames)
                    {
                        if (!seen.Add(name))
                        {
                            violations.Add($"{relative} ({typeDecl.Identifier.Text}): duplicate [JsonSerializable(typeof({name}))]");
                        }
                    }

                    var sorted = typeNames
                        .OrderBy(static n => n, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(static n => n, StringComparer.Ordinal)
                        .ToList();

                    for (var i = 0; i < typeNames.Count; i++)
                    {
                        if (!string.Equals(typeNames[i], sorted[i], StringComparison.Ordinal))
                        {
                            violations.Add(
                                $"{relative} ({typeDecl.Identifier.Text}): out of order at index {i} — found '{typeNames[i]}', expected '{sorted[i]}'"
                            );
                            break;
                        }
                    }
                }
            }
        }

        Assert.True(contextsChecked >= 10, $"Expected at least 10 JsonSerializerContext types; inspected {contextsChecked}.");
        ArchitectureAssert.NoViolations(
            violations,
            "Sort [JsonSerializable(typeof(...))] attributes alphabetically (OrdinalIgnoreCase) and remove duplicates."
        );
    }

    private static bool IsJsonSerializableAttribute(AttributeSyntax attr)
    {
        var name = attr.Name.ToString();
        var last = name.LastIndexOf('.');
        var simple = last >= 0 ? name[(last + 1)..] : name;
        return simple is "JsonSerializable" or "JsonSerializableAttribute";
    }

    private static string? ExtractTypeArgument(AttributeSyntax attr)
    {
        var firstArg = attr.ArgumentList?.Arguments.FirstOrDefault()?.Expression;
        return firstArg is TypeOfExpressionSyntax typeOfExpr ? typeOfExpr.Type.ToString().Trim() : null;
    }
}
