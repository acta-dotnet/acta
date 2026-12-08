using System;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using Acta.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Acta.Generators.Internal;

/// <summary>
/// Emits the thin runtime <c>ActaSchema</c> parameter specs (<c>DbValueSpec&lt;T&gt;</c>), table-name list,
/// and PostgreSQL storage-parameter entries into <c>Acta.dll</c> directly from the <c>Acta.SchemaModel</c>
/// entity source files supplied as <c>AdditionalFiles</c>. Keeps all entity classes, attributes, DDL specs,
/// and <c>EntityBinder</c> out of the shipped runtime package while preserving a single source of truth.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class ActaRuntimeSchemaGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var entities = context
            .AdditionalTextsProvider.Where(static file => file.Path.EndsWith("Entity.cs", StringComparison.OrdinalIgnoreCase))
            .Select(static (file, ct) => ParseEntityFile(file, ct))
            .Where(static e => e is not null)
            .Select(static (e, _) => e!.Value);

        context.RegisterSourceOutput(entities.Collect(), static (spc, items) => Emit(spc, items));
    }

    private static RuntimeEntityInfo? ParseEntityFile(AdditionalText file, CancellationToken ct)
    {
        var sourceText = file.GetText(ct);
        if (sourceText is null)
        {
            return null;
        }

        var tree = CSharpSyntaxTree.ParseText(sourceText, cancellationToken: ct);
        var root = tree.GetCompilationUnitRoot(ct);

        foreach (var cls in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
        {
            var tableAttr = FindAttribute(cls.AttributeLists, "DbTable");
            if (tableAttr is null)
            {
                continue;
            }

            if (!TryReadTable(cls, tableAttr, out var tableName, out var fillFactor, out var aggressiveAutovacuum))
            {
                continue;
            }

            var columns = ImmutableArray.CreateBuilder<RuntimeColumnInfo>();
            foreach (var prop in cls.Members.OfType<PropertyDeclarationSyntax>())
            {
                var colAttr = FindAttribute(prop.AttributeLists, "DbColumn");
                if (colAttr is null)
                {
                    continue;
                }

                if (TryReadColumn(prop, colAttr, out var column))
                {
                    columns.Add(column);
                }
            }

            var entityName = cls.Identifier.ValueText;
            var accessorName = entityName.EndsWith("Entity", StringComparison.Ordinal)
                ? entityName.Substring(0, entityName.Length - "Entity".Length)
                : entityName;

            return new RuntimeEntityInfo(
                EntityName: entityName,
                AccessorName: accessorName,
                TableName: tableName,
                FillFactor: fillFactor,
                AggressiveAutovacuum: aggressiveAutovacuum,
                Columns: new EquatableArray<RuntimeColumnInfo>(columns.ToImmutable())
            );
        }

        return null;
    }

    private static bool TryReadTable(
        ClassDeclarationSyntax cls,
        AttributeSyntax attr,
        out string tableName,
        out int fillFactor,
        out bool aggressiveAutovacuum
    )
    {
        tableName = "";
        fillFactor = 0;
        aggressiveAutovacuum = false;

        var args = attr.ArgumentList?.Arguments;
        if (args is null || args.Value.Count == 0)
        {
            return false;
        }

        var positional = 0;
        foreach (var arg in args.Value)
        {
            if (arg.NameEquals is { } named)
            {
                var propName = named.Name.Identifier.ValueText;
                if (propName == "FillFactor" && TryReadInt(arg.Expression, out var ff))
                {
                    fillFactor = ff;
                }
                else if (propName == "AggressiveAutovacuum" && TryReadBool(arg.Expression, out var aav))
                {
                    aggressiveAutovacuum = aav;
                }
            }
            else if (positional == 0)
            {
                positional++;
                if (TryReadString(arg.Expression, out var s))
                {
                    tableName = s;
                }
            }
        }

        return tableName.Length > 0 && cls.Identifier.ValueText.Length > 0;
    }

    private static bool TryReadColumn(PropertyDeclarationSyntax prop, AttributeSyntax attr, out RuntimeColumnInfo column)
    {
        column = default;
        var args = attr.ArgumentList?.Arguments;
        if (args is null || args.Value.Count == 0)
        {
            return false;
        }

        string? columnName = null;
        string? kindName = null;
        string? sizeExpr = null;

        var positional = 0;
        foreach (var arg in args.Value)
        {
            if (arg.NameEquals is { } named)
            {
                if (named.Name.Identifier.ValueText == "Size")
                {
                    var text = arg.Expression.ToString().Trim();
                    if (text.Length > 0)
                    {
                        sizeExpr = text;
                    }
                }
            }
            else
            {
                if (positional == 0 && TryReadString(arg.Expression, out var s))
                {
                    columnName = s;
                }
                else if (positional == 1 && TryReadEnumMember(arg.Expression, out var kind))
                {
                    kindName = kind;
                }
                positional++;
            }
        }

        if (string.IsNullOrEmpty(columnName))
        {
            return false;
        }

        // One-argument [DbColumn("...")] declares an enum-backed [CodeKind] column; every family is byte-backed (ACTA0201).
        var resolvedKind = kindName ?? "Byte";
        var clrType = prop.Type.ToString().Trim();

        column = new RuntimeColumnInfo(
            AccessorName: EntityReader.PascalCase(columnName!),
            ColumnName: columnName!,
            ClrType: clrType,
            KindName: resolvedKind,
            SizeExpr: sizeExpr
        );
        return true;
    }

    private static AttributeSyntax? FindAttribute(SyntaxList<AttributeListSyntax> lists, string shortName)
    {
        foreach (var list in lists)
        {
            foreach (var attr in list.Attributes)
            {
                var name = attr.Name switch
                {
                    IdentifierNameSyntax id => id.Identifier.ValueText,
                    QualifiedNameSyntax q => q.Right.Identifier.ValueText,
                    AliasQualifiedNameSyntax a => a.Name.Identifier.ValueText,
                    _ => "",
                };
                if (name == shortName || name == shortName + "Attribute")
                {
                    return attr;
                }
            }
        }

        return null;
    }

    private static bool TryReadString(ExpressionSyntax expr, out string value)
    {
        if (expr is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.StringLiteralExpression))
        {
            value = lit.Token.ValueText;
            return true;
        }
        value = "";
        return false;
    }

    private static bool TryReadInt(ExpressionSyntax expr, out int value)
    {
        if (expr is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.NumericLiteralExpression) && lit.Token.Value is int i)
        {
            value = i;
            return true;
        }
        if (
            expr is PrefixUnaryExpressionSyntax unary
            && unary.IsKind(SyntaxKind.UnaryMinusExpression)
            && unary.Operand is LiteralExpressionSyntax inner
            && inner.IsKind(SyntaxKind.NumericLiteralExpression)
            && inner.Token.Value is int neg
        )
        {
            value = -neg;
            return true;
        }
        value = 0;
        return false;
    }

    private static bool TryReadBool(ExpressionSyntax expr, out bool value)
    {
        if (expr.IsKind(SyntaxKind.TrueLiteralExpression))
        {
            value = true;
            return true;
        }
        if (expr.IsKind(SyntaxKind.FalseLiteralExpression))
        {
            value = false;
            return true;
        }
        value = false;
        return false;
    }

    private static bool TryReadEnumMember(ExpressionSyntax expr, out string memberName)
    {
        if (expr is MemberAccessExpressionSyntax ma)
        {
            memberName = ma.Name.Identifier.ValueText;
            return true;
        }
        memberName = "";
        return false;
    }

    private static void Emit(SourceProductionContext spc, ImmutableArray<RuntimeEntityInfo> entities)
    {
        if (entities.IsDefaultOrEmpty)
        {
            return;
        }

        var byName = entities.Sort(static (a, b) => string.CompareOrdinal(a.EntityName, b.EntityName));
        var byTable = entities.Sort(static (a, b) => string.CompareOrdinal(a.TableName, b.TableName));

        var sb = new StringBuilder();
        GeneratorText.AutoGeneratedHeader(sb);
        sb.AppendLine("using System;");
        sb.AppendLine();
        sb.AppendLine("namespace Acta;");
        sb.AppendLine();
        sb.AppendLine("internal static partial class ActaSchema");
        sb.AppendLine("{");
        sb.AppendLine("    internal readonly struct PostgresTableStorage(string tableName, int fillFactor, bool aggressiveAutovacuum)");
        sb.AppendLine("    {");
        sb.AppendLine("        public readonly string TableName = tableName;");
        sb.AppendLine("        public readonly int FillFactor = fillFactor;");
        sb.AppendLine("        public readonly bool AggressiveAutovacuum = aggressiveAutovacuum;");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    public static readonly string[] TableNames =");
        sb.AppendLine("    [");
        foreach (var e in byTable)
        {
            sb.AppendLine($"        \"{e.TableName}\",");
        }
        sb.AppendLine("    ];");
        sb.AppendLine();
        sb.AppendLine("    public static readonly PostgresTableStorage[] PostgresStorageTables =");
        sb.AppendLine("    [");
        foreach (var e in byTable)
        {
            if (e.FillFactor > 0 || e.AggressiveAutovacuum)
            {
                var ff = e.FillFactor.ToString(CultureInfo.InvariantCulture);
                var aav = e.AggressiveAutovacuum ? "true" : "false";
                sb.AppendLine($"        new(\"{e.TableName}\", {ff}, {aav}),");
            }
        }
        sb.AppendLine("    ];");
        sb.AppendLine();

        foreach (var e in byName)
        {
            sb.AppendLine($"    public static class {e.AccessorName}");
            sb.AppendLine("    {");
            foreach (var c in e.Columns)
            {
                var sizeArg = c.SizeExpr is { } s ? ", " + s : "";
                sb.AppendLine(
                    $"        public static readonly DbValueSpec<{c.ClrType}> {c.AccessorName} = new(\"p_{c.ColumnName}\", DbKind.{c.KindName}{sizeArg});"
                );
            }
            sb.AppendLine("    }");
            sb.AppendLine();
        }

        sb.AppendLine("}");
        spc.AddSource("ActaSchema.Runtime.g.cs", sb.ToString());
    }

    private readonly record struct RuntimeEntityInfo(
        string EntityName,
        string AccessorName,
        string TableName,
        int FillFactor,
        bool AggressiveAutovacuum,
        EquatableArray<RuntimeColumnInfo> Columns
    );

    private readonly record struct RuntimeColumnInfo(
        string AccessorName,
        string ColumnName,
        string ClrType,
        string KindName,
        string? SizeExpr
    );
}
