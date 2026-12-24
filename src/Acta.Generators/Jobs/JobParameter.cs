using Microsoft.CodeAnalysis;

namespace Acta.Generators;

/// <summary>An input parameter of a handler, with its type spelled as each place that writes it needs.</summary>
internal sealed record JobParameter(
    string Name,
    // With a reference type's nullable annotation, since an argument record's member may be null.
    string AnnotatedTypeDisplay,
    // The type JSON metadata is registered for: T for a Nullable<T>, and no annotation.
    string UnwrappedTypeDisplay,
    bool AcceptsNull
)
{
    private static readonly SymbolDisplayFormat Annotated = SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(
        SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier
    );

    public static JobParameter Read(IParameterSymbol parameter)
    {
        var type = parameter.Type;
        var underlying = type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
            ? nullable.TypeArguments[0]
            : null;
        return new JobParameter(
            parameter.Name,
            type.ToDisplayString(Annotated),
            ManifestSourceWriter.DisplayName(underlying ?? type),
            AcceptsNull: underlying is not null || type.IsReferenceType
        );
    }
}
