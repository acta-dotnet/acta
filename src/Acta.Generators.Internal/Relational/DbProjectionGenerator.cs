using System;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Acta.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Acta.Generators.GeneratorSymbols;
using static Acta.Generators.Internal.ProjectionReader;
using static Acta.Generators.Internal.ProjectionSourceWriter;

namespace Acta.Generators.Internal;

/// <summary>
/// Emits <c>DbDataReader</c> binders: for each type marked <c>[DbProjection]</c>, by position unless it
/// asks for <c>ByName</c>, and for every other type the code passes to <c>DbProjectionResolver.Resolve&lt;T&gt;()</c>,
/// by column name. The call is the declaration, so a public model in <c>Acta</c> binds without an attribute.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class DbProjectionGenerator : IIncrementalGenerator
{
    internal const string DbProjectionAttr = "Acta.DbProjectionAttribute";
    internal const string ResolverMethodName = "__ActaTryResolveDbProjection";

    internal static readonly DiagnosticDescriptor ProjectionDeclaration = new(
        id: "ACTA0501",
        title: "Projection declarations must be materializable",
        messageFormat: "{0}",
        category: "ActaProjection",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true
    );

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var declaredProjections = context
            .SyntaxProvider.ForAttributeWithMetadataName(
                DbProjectionAttr,
                predicate: static (node, _) => node is TypeDeclarationSyntax,
                transform: static (ctx, _) => Transform(ctx)
            )
            .Where(static p => p is not null)
            .Select(static (p, _) => p!.Value);

        var resolvedProjections = context
            .SyntaxProvider.CreateSyntaxProvider(
                predicate: static (node, _) => IsResolveCall(node),
                transform: static (ctx, ct) => TransformResolved(ctx, ct)
            )
            .Where(static p => p is not null)
            .Select(static (p, _) => p!.Value);

        // A declared type keeps its declared binding when the code also resolves it: declarations come first.
        var projections = declaredProjections
            .Collect()
            .Combine(resolvedProjections.Collect())
            .Select(
                static (pair, _) =>
                    pair
                        .Left.AddRange(pair.Right)
                        .GroupBy(static p => p.TypeFqn, StringComparer.Ordinal)
                        .Select(static g => g.First())
                        .ToImmutableArray()
            );

        context.RegisterSourceOutput(projections, static (spc, items) =>
        {
            foreach (var diagnostic in items.SelectMany(static p => p.Diagnostics))
            {
                spc.ReportDiagnostic(diagnostic.ToDiagnostic());
            }

            Emit(spc, items);
        });
    }

    internal static void Emit(SourceProductionContext spc, ImmutableArray<ProjectionInfo> projections)
    {
        var emittable = projections.Where(static p => p.Diagnostics.Length == 0).ToArray();
        if (emittable.Length == 0)
        {
            return;
        }

        foreach (var group in emittable.GroupBy(static p => p.NamespaceName))
        {
            var ordered = group.OrderBy(static p => p.MethodName, StringComparer.Ordinal).ToImmutableArray();
            spc.AddSource($"{HintPart(group.Key)}.DbProjectionBinder.g.cs", EmitNamespaceBinder(group.Key, ordered));
        }

        spc.AddSource("Acta.DbProjectionResolver.g.cs", EmitResolver([.. emittable]));
    }

    internal readonly record struct ProjectionInfo(
        string NamespaceName,
        string TypeName,
        string TypeFqn,
        string MethodName,
        bool ByName,
        EquatableArray<ProjectionMemberInfo> Members,
        EquatableArray<DiagnosticInfo> Diagnostics
    )
    {
        public string ColumnsName => TypeName + "Columns";
    }

    internal readonly record struct ProjectionMemberInfo(
        string Name,
        bool IsNullable,
        ProjectionMemberKind Kind,
        string? EnumTypeFqn,
        string? DecoderFqn,
        string? RefTypeFqn
    )
    {
        /// <summary>The column the member reads: its name in snake_case.</summary>
        public string Column => SnakeCase(Name);

        internal static string SnakeCase(string name)
        {
            var sb = new StringBuilder(name.Length + 4);
            for (var i = 0; i < name.Length; i++)
            {
                if (char.IsUpper(name[i]) && i > 0)
                {
                    sb.Append('_');
                }
                sb.Append(char.ToLowerInvariant(name[i]));
            }
            return sb.ToString();
        }

        public static ProjectionMemberInfo? Create(
            IParameterSymbol parameter,
            LocationInfo location,
            ImmutableArray<DiagnosticInfo>.Builder diagnostics
        )
        {
            var (isNullable, nonNullableType) = AnalyzeType(parameter.Type);
            string? enumTypeFqn = null;
            string? decoderFqn = null;
            var kind = KindOf(nonNullableType);

            if (nonNullableType is INamedTypeSymbol { TypeKind: TypeKind.Enum } enumType)
            {
                enumTypeFqn = enumType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                decoderFqn = CodeFamilyNames.DecoderFqn(enumType);
                kind =
                    enumType.EnumUnderlyingType?.SpecialType == SpecialType.System_Byte
                        ? ProjectionMemberKind.Byte
                        : ProjectionMemberKind.Unsupported;
            }

            if (kind == ProjectionMemberKind.Unsupported)
            {
                diagnostics.Add(
                    ProjectionDeclaration,
                    location,
                    $"[DbProjection] parameter '{parameter.Name}' has unsupported type '{parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}'."
                );
                return null;
            }

            var refTypeFqn =
                kind == ProjectionMemberKind.Ref ? nonNullableType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) : null;
            return new ProjectionMemberInfo(parameter.Name, isNullable, kind, enumTypeFqn, decoderFqn, refTypeFqn);
        }

        internal static ProjectionMemberKind KindOf(ITypeSymbol type) =>
            type.SpecialType switch
            {
                SpecialType.System_Boolean => ProjectionMemberKind.Boolean,
                SpecialType.System_Byte => ProjectionMemberKind.Byte,
                SpecialType.System_Int32 => ProjectionMemberKind.Int32,
                SpecialType.System_Int64 => ProjectionMemberKind.Int64,
                SpecialType.System_String => ProjectionMemberKind.String,
                _ => type.ToDisplayString() switch
                {
                    "System.Guid" => ProjectionMemberKind.Guid,
                    "System.DateTime" => ProjectionMemberKind.UtcInstant,
                    _ when IsRef(type) => ProjectionMemberKind.Ref,
                    _ when IsByteArray(type) => ProjectionMemberKind.Bytes,
                    _ when IsNamedGeneric(type, "System.ReadOnlyMemory<T>") && IsByteType(((INamedTypeSymbol)type).TypeArguments[0]) =>
                        ProjectionMemberKind.ReadOnlyMemoryBytes,
                    _ => ProjectionMemberKind.Unsupported,
                },
            };

        /// <summary>A ref is a struct built from a Guid and the ledger it is addressed to: JobRef, AlertRef, WorkerRef.</summary>
        internal static bool IsRef(ITypeSymbol type) =>
            type is INamedTypeSymbol { TypeKind: TypeKind.Struct } named
            && named.InstanceConstructors.Any(static c =>
                c.Parameters.Length == 2
                && c.Parameters[0].Type.ToDisplayString() == "System.Guid"
                && c.Parameters[1].Type.SpecialType == SpecialType.System_String
                && c.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal
            );

        internal static bool IsByteArray(ITypeSymbol type) => type is IArrayTypeSymbol array && IsByteType(array.ElementType);

        internal static bool IsNamedGeneric(ITypeSymbol type, string metadataName) =>
            type is INamedTypeSymbol named && named.OriginalDefinition.ToDisplayString() == metadataName;

        internal static bool IsByteType(ITypeSymbol type) => type.SpecialType == SpecialType.System_Byte;
    }

    internal enum ProjectionMemberKind
    {
        Unsupported,
        Boolean,
        Byte,
        Int32,
        Int64,
        Guid,
        Ref,
        UtcInstant,
        String,
        Bytes,
        ReadOnlyMemoryBytes,
    }
}
