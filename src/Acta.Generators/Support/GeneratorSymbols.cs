using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Acta.Generators;

/// <summary>The symbol questions the generators and analyzers share.</summary>
internal static class GeneratorSymbols
{
    /// <summary>Whether <paramref name="a"/> is an attribute of the class <paramref name="metadataName"/>.</summary>
    internal static bool Match(AttributeData a, string metadataName) => a.AttributeClass?.ToDisplayString() == metadataName;

    /// <summary>The name of the enum member an enum-typed constant holds, or null when no member holds it.</summary>
    internal static string? EnumMemberName(TypedConstant c)
    {
        if (c.Type is not INamedTypeSymbol enumType || enumType.TypeKind != TypeKind.Enum)
        {
            return null;
        }
        var value = c.Value;
        foreach (var member in enumType.GetMembers())
        {
            if (member is IFieldSymbol f && f.HasConstantValue && Equals(f.ConstantValue, value))
            {
                return f.Name;
            }
        }
        return null;
    }

    /// <summary>
    /// Whether a value of <paramref name="type"/> may be null, and the type a <c>Nullable&lt;T&gt;</c> holds: a value type
    /// is nullable only as <c>Nullable&lt;T&gt;</c>, a reference type when annotated <c>T?</c>.
    /// </summary>
    internal static (bool IsNullable, ITypeSymbol NonNullableType) AnalyzeType(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol nt && nt.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
        {
            return (true, nt.TypeArguments[0]);
        }

        if (type.IsValueType)
        {
            return (false, type);
        }

        return (type.NullableAnnotation == NullableAnnotation.Annotated, type);
    }

    /// <summary><paramref name="type"/> and its base types, nearest first, up to and including <c>object</c>.</summary>
    internal static IEnumerable<ITypeSymbol> SelfAndBaseTypes(ITypeSymbol? type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            yield return current;
        }
    }

    /// <summary>Whether <paramref name="type"/> is <paramref name="baseType"/> or derives from it.</summary>
    internal static bool IsOrDerives(ITypeSymbol? type, INamedTypeSymbol? baseType) =>
        SelfAndBaseTypes(type).Any(current => SymbolEqualityComparer.Default.Equals(current, baseType));
}
