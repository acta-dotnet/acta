using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Acta.Tests.Architecture;

/// <summary>
/// Enforces Acta's zero-value enum convention across all 11 <c>src/</c> projects: every <c>public enum</c>
/// must define an explicit <c>0</c> member so <c>default(T)</c> is always a named, distinguishable value.
/// </summary>
public sealed class EnumDefaultValueTests
{
    [Fact]
    public void Every_public_enum_in_shipped_assemblies_defines_a_zero_member()
    {
        var missing = new List<string>();
        var checkedCount = 0;

        foreach (var type in ShippedCode.Types)
        {
            if (!type.IsEnum || !type.IsVisible)
            {
                continue;
            }

            checkedCount++;
            var zero = Convert.ChangeType(0, Enum.GetUnderlyingType(type), CultureInfo.InvariantCulture);
            if (!Enum.IsDefined(type, zero))
            {
                missing.Add($"{type.Assembly.GetName().Name}: {type.FullName}");
            }
        }

        Assert.True(checkedCount >= 40, $"Expected at least 40 public enums in shipped assemblies; checked {checkedCount}.");
        ArchitectureAssert.NoViolations(missing, "Every public enum must define an explicit 0 member (e.g., Unspecified = 0).");
    }

    [Fact]
    public void Every_public_enum_in_generators_defines_a_zero_member()
    {
        var generatorFiles = ShippedCode
            .SourceFiles("*.cs")
            .Where(f =>
                f.Relative.StartsWith("src/Acta.Generators/", StringComparison.Ordinal)
                || f.Relative.StartsWith("src/Acta.Generators.Internal/", StringComparison.Ordinal)
            )
            .ToList();

        var ct = TestContext.Current.CancellationToken;
        var missing = new List<string>();

        foreach (var (path, relative) in generatorFiles)
        {
            var root = CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: path, cancellationToken: ct).GetCompilationUnitRoot(ct);
            foreach (var decl in root.DescendantNodes().OfType<EnumDeclarationSyntax>())
            {
                if (!decl.Modifiers.Any(SyntaxKind.PublicKeyword))
                {
                    continue;
                }

                // Only check enums reachable as public outside the assembly (skip public enums nested in internal types).
                if (decl.Ancestors().OfType<BaseTypeDeclarationSyntax>().Any(parent => !parent.Modifiers.Any(SyntaxKind.PublicKeyword)))
                {
                    continue;
                }

                if (!DefinesZeroMember(decl))
                {
                    missing.Add($"{relative}: {decl.Identifier.Text}");
                }
            }
        }

        Assert.NotEmpty(generatorFiles);
        ArchitectureAssert.NoViolations(missing, "Every public enum in generator projects must define a 0 member.");
    }

    private static bool DefinesZeroMember(EnumDeclarationSyntax decl)
    {
        long nextValue = 0;
        foreach (var member in decl.Members)
        {
            if (member.EqualsValue is null)
            {
                if (nextValue == 0)
                {
                    return true;
                }

                nextValue++;
                continue;
            }

            if (member.EqualsValue.Value is LiteralExpressionSyntax { Token.Value: IConvertible literal })
            {
                nextValue = Convert.ToInt64(literal, CultureInfo.InvariantCulture);
                if (nextValue == 0)
                {
                    return true;
                }

                nextValue++;
            }
        }

        return false;
    }
}
