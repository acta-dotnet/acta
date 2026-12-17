using System.Collections.Generic;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Acta.Generators;

/// <summary>
/// A top-level type the project declares: its C# namespace, dotted and empty for the global one, its name, and where
/// the name is written.
/// </summary>
internal sealed record OwnType(string Namespace, string Name, LocationInfo Location)
{
    public static OwnType? Read(GeneratorSyntaxContext context, CancellationToken ct)
    {
        var declaration = (BaseTypeDeclarationSyntax)context.Node;
        return context.SemanticModel.GetDeclaredSymbol(declaration, ct) is not { } type
            ? null
            : new OwnType(Dotted(type.ContainingNamespace), type.Name, LocationInfo.From(declaration.Identifier.GetLocation()));
    }

    private static string Dotted(INamespaceSymbol? at)
    {
        var names = new Stack<string>();
        for (; at is { IsGlobalNamespace: false }; at = at.ContainingNamespace)
        {
            names.Push(at.Name);
        }
        return string.Join(".", names);
    }
}
