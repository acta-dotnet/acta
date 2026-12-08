using System.Text.RegularExpressions;
using Xunit;

namespace Acta.Tests.Conformance.Sql;

/// <summary>
/// Guards SQL Server collation spelling and <c>CaseExact</c> table-variable/temp-table columns across
/// operations, views, and migrations: every <c>COLLATE</c> token must use canonical casing, and every
/// local table column matching a <c>CaseExact</c> schema column must carry <c>Latin1_General_100_BIN2_UTF8</c>.
/// </summary>
public static partial class SqlCollationCasingAndTableVarAssert
{
    private static readonly HashSet<string> AllowedMssqlCollations = new(
        ["Latin1_General_100_BIN2_UTF8", "Latin1_General_100_BIN2", "DATABASE_DEFAULT"],
        StringComparer.Ordinal
    );

    private static readonly HashSet<string> CaseExactColumns = BuildCaseExactColumns();

    public static void AssertCollationAndTableVars(string dialectToken)
    {
        if (dialectToken != "mssql")
        {
            return;
        }

        var failures = new List<string>();
        foreach (var (logicalPath, rawSql) in ProviderSqlResources.Enumerate(dialectToken, includeMigrations: true, includeViews: true))
        {
            var checkTableVars = logicalPath.StartsWith("Operations/", StringComparison.Ordinal);
            failures.AddRange(ScanContent(logicalPath, rawSql, checkTableVars));
        }

        if (failures.Count > 0)
        {
            Assert.Fail(string.Join("\n", failures));
        }
    }

    /// <summary>
    /// Per-content scan exposed internally for synthetic unit tests.
    /// </summary>
    internal static IEnumerable<string> ScanContent(string logicalPath, string rawSql, bool checkTableVars = true)
    {
        var masked = SqlCommentPolicyAssert.MaskStringsAndComments(rawSql);
        foreach (Match match in CollateClause().Matches(masked))
        {
            var collation = match.Groups[1].Value;
            if (!AllowedMssqlCollations.Contains(collation))
            {
                var line = LineOf(masked, match.Index);
                yield return $"{logicalPath}:{line}: non-canonical SQL Server collation '{collation}' (use Latin1_General_100_BIN2_UTF8, Latin1_General_100_BIN2, or DATABASE_DEFAULT)";
            }
        }

        if (!checkTableVars)
        {
            yield break;
        }

        foreach (Match table in LocalTableDeclaration().Matches(masked))
        {
            var body = table.Groups["body"].Value;
            var bodyOffset = table.Groups["body"].Index;
            foreach (var item in SplitTopLevelItems(body))
            {
                var col = TableColumnDef().Match(item.Text);
                if (!col.Success)
                {
                    continue;
                }

                var colName = col.Groups["name"].Value;
                if (!CaseExactColumns.Contains(colName))
                {
                    continue;
                }

                if (!item.Text.Contains("COLLATE Latin1_General_100_BIN2_UTF8", StringComparison.Ordinal))
                {
                    var line = LineOf(masked, bodyOffset + item.Offset + col.Groups["name"].Index);
                    yield return $"{logicalPath}:{line}: local table column '{colName}' matches a CaseExact schema column and must declare COLLATE Latin1_General_100_BIN2_UTF8";
                }
            }
        }
    }

    private static HashSet<string> BuildCaseExactColumns()
    {
        var names = ActaEntitySchema
            .Entities.SelectMany(static e => e.Columns)
            .Where(static c => c.CaseExact)
            .Select(static c => c.Name)
            .ToHashSet(StringComparer.Ordinal);
        names.UnionWith(["job_name", "wait_signal_name"]);
        return names;
    }

    private static IEnumerable<(int Offset, string Text)> SplitTopLevelItems(string text)
    {
        var start = 0;
        var depth = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (c == ',' && depth == 0)
            {
                yield return (start, text[start..i]);
                start = i + 1;
            }
        }

        if (start <= text.Length)
        {
            yield return (start, text[start..]);
        }
    }

    private static int LineOf(string text, int index) => 1 + text.AsSpan(0, index).Count('\n');

    [GeneratedRegex(@"\bCOLLATE\s+([A-Za-z0-9_]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CollateClause();

    [GeneratedRegex(
        @"\b(?:DECLARE\s+@\w+\s+TABLE|CREATE\s+TABLE\s+#\w+)\s*\((?<body>(?>(?:[^()]|\((?<d>)|\)(?<-d>))*(?(d)(?!))))\)",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant
    )]
    private static partial Regex LocalTableDeclaration();

    [GeneratedRegex(@"^\s*(?<name>[a-z_][a-z0-9_]*)\s+VARCHAR\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TableColumnDef();
}
