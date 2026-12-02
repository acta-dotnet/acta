using System.Linq;
using Microsoft.CodeAnalysis;

namespace Acta.Generators;

/// <summary>
/// The namespace an assembly's <c>[assembly: JobNamespace(...)]</c> declares, trimmed and lowercased as the runtime's
/// <c>NameSyntax.Canonicalize</c> stores a name, and where it is declared.
/// </summary>
internal sealed record DeclaredNamespace(string Name, LocationInfo Location)
{
    internal const string AttributeMetadataName = "Acta.JobNamespaceAttribute";

    /// <summary>The assembly's declaration, or null when it declares none.</summary>
    public static DeclaredNamespace? Read(IAssemblySymbol assembly)
    {
        var attr = assembly.GetAttributes().FirstOrDefault(a => GeneratorSymbols.Match(a, AttributeMetadataName));
        return attr is null || attr.ConstructorArguments.Length != 1
            ? null
            : new DeclaredNamespace(
                (attr.ConstructorArguments[0].Value as string ?? "").Trim().ToLowerInvariant(),
                attr.ApplicationSyntaxReference?.GetSyntax().GetLocation() is { } location ? LocationInfo.From(location) : default
            );
    }
}
