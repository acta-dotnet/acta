using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Acta.Tests.Architecture;

/// <summary>
/// Enforces Acta's <c>sealed</c>-by-default convention across every shipped assembly and source generator:
/// every concrete (non-<c>abstract</c>, non-<c>static</c>) class or record class that has no derived type
/// in <c>src/</c> must be <c>sealed</c>.
/// </summary>
public sealed class TypeSealingTests
{
    [Fact]
    public void Every_concrete_leaf_class_in_shipped_assemblies_is_sealed()
    {
        var baseTypes = new HashSet<Type>();
        foreach (var type in ShippedCode.Types)
        {
            if (type.BaseType is { } parent && parent != typeof(object) && parent != typeof(ValueType))
            {
                baseTypes.Add(parent.IsGenericType ? parent.GetGenericTypeDefinition() : parent);
            }
        }

        var unsealed = new List<string>();
        var concreteChecked = 0;

        foreach (var type in ShippedCode.Types)
        {
            if (!type.IsClass || type.IsAbstract || typeof(Delegate).IsAssignableFrom(type))
            {
                continue;
            }

            concreteChecked++;
            if (type.IsSealed)
            {
                continue;
            }

            var lookup = type.IsGenericType ? type.GetGenericTypeDefinition() : type;
            if (!baseTypes.Contains(lookup))
            {
                unsealed.Add($"{type.Assembly.GetName().Name}: {type.FullName}");
            }
        }

        Assert.True(concreteChecked > 300, $"Expected > 300 concrete classes in shipped assemblies; checked {concreteChecked}.");
        ArchitectureAssert.NoViolations(unsealed, "Mark leaf classes and records 'sealed' unless designed for inheritance.");
    }

    [Fact]
    public void Every_concrete_leaf_class_in_generators_is_sealed()
    {
        var generatorFiles = ShippedCode
            .SourceFiles("*.cs")
            .Where(f =>
                f.Relative.StartsWith("src/Acta.Generators/", StringComparison.Ordinal)
                || f.Relative.StartsWith("src/Acta.Generators.Internal/", StringComparison.Ordinal)
            )
            .ToList();

        var ct = TestContext.Current.CancellationToken;
        var trees = generatorFiles
            .Select(f =>
                (
                    f.Relative,
                    Root: CSharpSyntaxTree
                        .ParseText(File.ReadAllText(f.Path), path: f.Path, cancellationToken: ct)
                        .GetCompilationUnitRoot(ct)
                )
            )
            .ToList();
        var referencedBases = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, root) in trees)
        {
            foreach (var decl in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
            {
                if (decl.BaseList is null)
                {
                    continue;
                }
                foreach (var baseType in decl.BaseList.Types)
                {
                    var text = baseType.Type.ToString();
                    var generic = text.IndexOf('<');
                    if (generic >= 0)
                    {
                        text = text[..generic];
                    }
                    var dot = text.LastIndexOf('.');
                    referencedBases.Add(dot >= 0 ? text[(dot + 1)..] : text);
                }
            }
        }

        var unsealed = new List<string>();
        foreach (var (relative, root) in trees)
        {
            foreach (var decl in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
            {
                if (decl is not ClassDeclarationSyntax and not RecordDeclarationSyntax)
                {
                    continue;
                }
                if (decl is RecordDeclarationSyntax rec && rec.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword))
                {
                    continue;
                }

                var mods = decl.Modifiers;
                if (mods.Any(SyntaxKind.SealedKeyword) || mods.Any(SyntaxKind.AbstractKeyword) || mods.Any(SyntaxKind.StaticKeyword))
                {
                    continue;
                }

                if (!referencedBases.Contains(decl.Identifier.Text))
                {
                    unsealed.Add($"{relative}: {decl.Identifier.Text}");
                }
            }
        }

        Assert.NotEmpty(generatorFiles);
        ArchitectureAssert.NoViolations(unsealed, "Mark leaf classes and records in generators 'sealed'.");
    }
}
