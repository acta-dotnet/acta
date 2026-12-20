using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace Acta.Tests.Conformance.Sql;

/// <summary>
/// Holds every PostgreSQL row lock on <c>jobs</c> to <c>FOR NO KEY UPDATE</c> or weaker: a foreign key to <c>jobs</c>
/// is checked again under a key-share lock, which waits for <c>FOR UPDATE</c> (docs/sql-internals.md, "Job lock
/// order"). Only <c>PurgeExpiredJobs</c>, which deletes the row, asks <c>FOR UPDATE</c>.
/// </summary>
public static partial class PgJobRowLockAssert
{
    public static void AssertJobRowLocksPassKeyChecks()
    {
        var failures = ProviderSqlResources.Enumerate("pg").SelectMany(r => ScanContent(r.LogicalPath, r.Sql)).ToList();
        if (failures.Count > 0)
        {
            Assert.Fail(string.Join("\n", failures));
        }
    }

    /// <summary>
    /// Per-content scan exposed internally for synthetic unit tests.
    /// </summary>
    internal static IEnumerable<string> ScanContent(string logicalPath, string rawSql)
    {
        if (ProviderSqlResources.Stem(logicalPath) == "PurgeExpiredJobs")
        {
            yield break;
        }

        var masked = SqlCommentPolicyAssert.MaskStringsAndComments(rawSql);
        foreach (Match clause in ForUpdate().Matches(masked))
        {
            // Without OF the clause locks every table of its SELECT; with it, the aliases named.
            var named = clause.Groups["of"].Success ? clause.Groups["of"].Value.Split(',', StringSplitOptions.TrimEntries) : null;
            foreach (Match jobs in JobsTable().Matches(OwnSelect(masked, clause.Index)))
            {
                if (named is null || named.Contains(jobs.Groups["alias"].Value))
                {
                    var line = 1 + masked.Take(clause.Index).Count(c => c == '\n');
                    yield return $"{logicalPath}:{line}: a row lock on jobs asks FOR NO KEY UPDATE, the lock a foreign-key check passes";
                }
            }
        }
    }

    /// <summary>
    /// The SELECT a lock clause ends, from the parenthesis or semicolon that opens it, with its subqueries blanked.
    /// </summary>
    private static string OwnSelect(string sql, int clauseIndex)
    {
        var start = clauseIndex;
        for (var depth = 0; start > 0; start--)
        {
            var c = sql[start - 1];
            if (c == ')')
            {
                depth++;
            }
            else if ((c == '(' && --depth < 0) || (c == ';' && depth == 0))
            {
                break;
            }
        }

        var own = new StringBuilder(clauseIndex - start);
        for (int i = start, depth = 0; i < clauseIndex; i++)
        {
            depth += sql[i] == '(' ? 1 : 0;
            own.Append(depth == 0 ? sql[i] : ' ');
            depth -= sql[i] == ')' ? 1 : 0;
        }

        return own.ToString();
    }

    [GeneratedRegex(@"\bFOR\s+UPDATE\b(\s+OF\s+(?<of>\w+(\s*,\s*\w+)*))?", RegexOptions.IgnoreCase)]
    private static partial Regex ForUpdate();

    [GeneratedRegex(@"\{\{schema\}\}\.jobs\s+(AS\s+)?(?<alias>\w+)", RegexOptions.IgnoreCase)]
    private static partial Regex JobsTable();
}
