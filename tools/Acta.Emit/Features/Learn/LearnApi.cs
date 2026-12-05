using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Acta.Emit.Features.Learn;

/// <summary>
/// The API names a how-to's steps use, which the question on <c>/learn</c> finds it by. A name counts when the approved
/// public surface declares it and it has two capitals or more: a one-word name such as <c>Status</c> stands in most
/// programs and says nothing about one.
/// </summary>
internal static partial class LearnApi
{
    public const string SurfaceFile = "tests/Acta.Tests/Contracts/PublicApiSurface.approved.txt";

    /// <summary>
    /// The names the surface declares: a type's simple name, and a member's but a constructor. Each is named as code
    /// writes it: an attribute without <c>Attribute</c>, an extension property without the <c>get_</c> the surface
    /// prints before it.
    /// </summary>
    public static HashSet<string> Declared(string surface)
    {
        var declared = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in surface.Split('\n'))
        {
            if (line.Trim().Length == 0 || line.StartsWith('#') || line.Contains(".ctor", StringComparison.Ordinal))
            {
                continue;
            }
            var name = (char.IsWhiteSpace(line[0]) ? MemberName() : TypeName()).Match(line).Groups["name"].Value;
            name = name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^"Attribute".Length] : name;
            name = name.StartsWith("get_", StringComparison.Ordinal) ? name["get_".Length..] : name;
            if (name.Count(char.IsAsciiLetterUpper) >= 2)
            {
                declared.Add(name);
            }
        }
        return declared;
    }

    /// <summary>
    /// The declared names a program uses on the lines <paramref name="marked"/> accepts, counted from 0. An expression
    /// inside an interpolated string is code; a comment and the text of a string are not.
    /// </summary>
    public static IEnumerable<string> UsedBy(string program, Func<int, bool> marked, IReadOnlySet<string> declared) =>
        CSharpSyntaxTree
            .ParseText(program)
            .GetRoot()
            .DescendantTokens()
            .Where(token => token.IsKind(SyntaxKind.IdentifierToken) && declared.Contains(token.ValueText))
            .Where(token => marked(token.GetLocation().GetLineSpan().StartLinePosition.Line))
            .Select(token => token.ValueText);

    /// <summary>A type's line: its kind, its full name, then its type parameters and its base.</summary>
    [GeneratedRegex(@"^(?:[a-z]+ )*(?:\w+\.)*(?<name>\w+)")]
    private static partial Regex TypeName();

    /// <summary>A member's line names it before its parameters, its accessors, or its value; a field's line ends with it.</summary>
    [GeneratedRegex(@"(?<name>\w+)(?:<[^>]+>)?\(|(?<name>\w+) \{|(?<name>\w+) = |(?<name>\w+)\s*$")]
    private static partial Regex MemberName();
}
