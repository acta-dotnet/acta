using System;
using System.Collections.Immutable;
using System.Linq;
using Acta.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Acta.Generators.Internal.EntityReader;
using static Acta.Generators.Internal.SchemaSourceWriter;

namespace Acta.Generators.Internal;

/// <summary>
/// AOT-first schema generator. Emits per-entity <c>ActaEntitySchema.{Entity}Table</c> accessors, the
/// <c>ActaEntitySchema.Entities</c> manifest, a typeof-switch
/// <c>For&lt;T&gt;()</c> dispatcher, and ordinal <c>EntityBinder</c> bodies.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class ActaSchemaGenerator : IIncrementalGenerator
{
    internal const string DbTableAttr = "Acta.DbTableAttribute";
    internal const string DbColumnAttr = "Acta.DbColumnAttribute";
    internal const string DbPrimaryKeyAttr = "Acta.DbPrimaryKeyAttribute";
    internal const string DbIndexAttr = "Acta.DbIndexAttribute";
    internal const string DbUniqueIndexAttr = "Acta.DbUniqueIndexAttribute";
    internal const string DbCheckAttr = "Acta.DbCheckAttribute";
    internal const string DbForeignKeyAttr = "Acta.DbForeignKeyAttribute";
    internal const string DbConcurrencyTokenAttr = "Acta.DbConcurrencyTokenAttribute";
    internal const string CodeKindAttr = "Acta.CodeKindAttribute";

    /// <summary>
    /// ACTA04xx diagnostics: see docs/architecture-decisions.md, "AOT and SQL parameter metadata".
    /// Messages are fully formatted at the check site; every descriptor passes them through.
    /// </summary>
    internal static readonly DiagnosticDescriptor SchemaDeclaration = new(
        id: "ACTA0401",
        title: "Schema declarations must be complete",
        messageFormat: "{0}",
        category: "ActaSchema",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true
    );

    internal static readonly DiagnosticDescriptor ColumnMapping = new(
        id: "ACTA0402",
        title: "Column mappings must match the CLR type",
        messageFormat: "{0}",
        category: "ActaSchema",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true
    );

    internal static readonly DiagnosticDescriptor ColumnDefault = new(
        id: "ACTA0403",
        title: "Column defaults must match the kind and allocation",
        messageFormat: "{0}",
        category: "ActaSchema",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true
    );

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var entities = context
            .SyntaxProvider.ForAttributeWithMetadataName(
                DbTableAttr,
                predicate: static (n, _) => n is ClassDeclarationSyntax,
                transform: static (ctx, _) => Transform(ctx)
            )
            .Where(static e => e is not null)
            .Select(static (e, _) => e!.Value);

        // Report diagnostics per-entity (each entity carries its own list).
        context.RegisterSourceOutput(entities, static (spc, e) =>
        {
            foreach (var d in e.Diagnostics)
            {
                spc.ReportDiagnostic(d.ToDiagnostic());
            }
        });

        context.RegisterSourceOutput(entities.Collect(), static (spc, items) => Emit(spc, items));
    }

    internal static void Emit(SourceProductionContext spc, ImmutableArray<EntityInfo> entities)
    {
        if (entities.IsDefaultOrEmpty)
        {
            return;
        }

        var sorted = entities.Sort(static (a, b) => string.CompareOrdinal(a.EntityName, b.EntityName));

        // ACTA0401, cross-entity facts: table names collide, FK targets resolve.
        foreach (var group in sorted.GroupBy(e => e.TableName, StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            foreach (var entity in group)
            {
                spc.ReportDiagnostic(
                    new DiagnosticInfo(
                        SchemaDeclaration,
                        entity.Location,
                        $"[DbTable] '{group.Key}' is declared by multiple entities; table names are unique"
                    ).ToDiagnostic()
                );
            }
        }

        var byFqn = sorted.ToDictionary(e => e.EntityFqn, StringComparer.Ordinal);
        foreach (var entity in sorted)
        {
            foreach (var fk in entity.ForeignKeys)
            {
                if (!byFqn.TryGetValue(fk.TargetFqn, out var target))
                {
                    spc.ReportDiagnostic(
                        new DiagnosticInfo(
                            SchemaDeclaration,
                            entity.Location,
                            $"[DbForeignKey] '{fk.Name}' on '{entity.EntityName}' targets '{fk.TargetFqn}', which is not a [DbTable] entity"
                        ).ToDiagnostic()
                    );
                }
                else if (!target.Columns.Any(c => c.ColumnName == fk.TargetColumn))
                {
                    spc.ReportDiagnostic(
                        new DiagnosticInfo(
                            SchemaDeclaration,
                            entity.Location,
                            $"[DbForeignKey] '{fk.Name}' on '{entity.EntityName}' references unknown column '{fk.TargetColumn}' on '{target.EntityName}'"
                        ).ToDiagnostic()
                    );
                }
            }
        }

        // A PK-less entity already carries its ACTA0401; emitting accessors for it would not compile.
        var emittable = sorted.Where(e => e.PrimaryKeyColumns.Length > 0).ToImmutableArray();
        if (emittable.IsDefaultOrEmpty)
        {
            return;
        }

        spc.AddSource("ActaEntitySchema.Generated.cs", EmitActaSchema(emittable));
        spc.AddSource("EntityBinder.Generated.cs", EmitEntityBinder(emittable));
    }

    internal readonly record struct EntityInfo(
        string EntityName,
        string EntityFqn,
        string TableName,
        bool PageCompression,
        bool RowCompression,
        bool DisableLockEscalation,
        bool DisablePageLocks,
        int FillFactor,
        bool AggressiveAutovacuum,
        string? Sequence,
        string PrimaryKeyName,
        EquatableArray<string> PrimaryKeyColumns,
        EquatableArray<string> PrimaryKeySqlServerColumns,
        bool PrimaryKeyManual,
        string? PrimaryKeyIdentity,
        EquatableArray<ColumnInfo> Columns,
        EquatableArray<IndexInfo> Indexes,
        EquatableArray<CheckInfo> Checks,
        EquatableArray<ForeignKeyInfo> ForeignKeys,
        EquatableArray<DiagnosticInfo> Diagnostics,
        LocationInfo Location
    );

    internal readonly record struct ColumnInfo(
        string AccessorName,
        string ColumnName,
        string ClrPropertyName,
        string ClrPropertyTypeFqn,
        string NonNullableTypeFqn,
        string KindName,
        int? Size,
        bool IsNullable,
        string DefaultName,
        bool IsCoded,
        bool IsPrimaryKey,
        bool IsIdentity,
        int IdentityCache,
        bool IdentityRanged,
        bool IsConcurrencyToken,
        string? EnumTypeName,
        string? CodeKind,
        string? Generated,
        string? DecoderFqn,
        bool CaseExact,
        bool SqlServerWholeSeconds
    );

    internal readonly record struct IndexInfo(
        string Name,
        EquatableArray<string> Columns,
        EquatableArray<string> Descending,
        EquatableArray<string> Include,
        string? Filter,
        string Usage,
        bool IsUnique,
        bool OmitWhenPrimaryKeyLeads,
        int SqlServerFillFactor,
        EquatableArray<string> Dialects
    );

    internal readonly record struct CheckInfo(string Name, string Sql);

    internal readonly record struct ForeignKeyInfo(string Name, string Column, string TargetFqn, string TargetColumn, string OnDeleteName);
}
