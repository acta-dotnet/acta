using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Acta.Generators;

/// <summary>
/// The namespace a <c>[JobNamespace(...)]</c> on an assembly or a class declares, trimmed and lowercased as the runtime's
/// <c>NameSyntax.Canonicalize</c> stores a name, and where it is declared.
/// </summary>
internal sealed record DeclaredNamespace(string Name, LocationInfo Location)
{
    internal const string AttributeMetadataName = "Acta.JobNamespaceAttribute";

    /// <summary>The assembly's declaration, or null when it declares none.</summary>
    public static DeclaredNamespace? Read(IAssemblySymbol assembly) => Read(assembly.GetAttributes());

    /// <summary>
    /// The declaration of <paramref name="type"/>, else of its nearest containing type that has one, or null when none
    /// does. A base type's is never read.
    /// </summary>
    public static DeclaredNamespace? Read(INamedTypeSymbol? type)
    {
        for (; type is not null; type = type.ContainingType)
        {
            if (Read(type.GetAttributes()) is { } declared)
            {
                return declared;
            }
        }
        return null;
    }

    /// <summary>The declaration among <paramref name="attributes"/>, or null when they hold none.</summary>
    public static DeclaredNamespace? Read(ImmutableArray<AttributeData> attributes)
    {
        var attr = attributes.FirstOrDefault(a => GeneratorSymbols.Match(a, AttributeMetadataName));
        return attr is null || attr.ConstructorArguments.Length != 1
            ? null
            : new DeclaredNamespace(
                (attr.ConstructorArguments[0].Value as string ?? "").Trim().ToLowerInvariant(),
                attr.ApplicationSyntaxReference?.GetSyntax().GetLocation() is { } location ? LocationInfo.From(location) : default
            );
    }
}
