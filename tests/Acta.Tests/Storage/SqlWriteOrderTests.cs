using System.Text.RegularExpressions;
using Acta.Tests.Conformance.Sql;
using Xunit;

namespace Acta.Tests.Storage;

/// <summary>
/// An operation's three SQL files write the same tables in the same order: the change before its event, a child's rows
/// before its parent's when they are deleted. Two things read as no difference: writes of one table in a row, since one
/// dialect upserts where another updates and inserts; and a shorter path of its own that a server's file opens with, as
/// the batch completion's does for plain rows. A table that one dialect never writes is left out, and so is a row lock
/// written back as it stands (docs/sql-internals.md, "A read after a lock").
/// </summary>
public sealed partial class SqlWriteOrderTests
{
    // A write one dialect replaces with an object of its own; each entry says which.
    private static readonly HashSet<(string Stem, string Table)> OwnObject =
    [
        // SQL Server draws the fencing number from the sequence locks_fence_seq, for which the row stands in elsewhere.
        ("AcquireLock", "sequences"),
    ];

    [Fact]
    public void An_operations_three_files_write_the_same_tables_in_the_same_order()
    {
        var byDialect = ProviderSqlResources.Dialects.ToDictionary(
            d => d,
            d =>
                ProviderSqlResources
                    .Enumerate(d)
                    .ToDictionary(f => ProviderSqlResources.Stem(f.LogicalPath), f => Writes(f.Sql), StringComparer.Ordinal)
        );
        var shared = byDialect
            .Values.Select(ops => ops.Values.SelectMany(w => w).Select(w => w.Table).ToHashSet(StringComparer.Ordinal))
            .Aggregate(
                (a, b) =>
                {
                    a.IntersectWith(b);
                    return a;
                }
            );

        var failures = new List<string>();
        foreach (var stem in byDialect.Values.SelectMany(ops => ops.Keys).Distinct().Order(StringComparer.Ordinal))
        {
            var orders = byDialect
                .Where(d => d.Value.ContainsKey(stem))
                .Select(d =>
                    (
                        Dialect: d.Key,
                        Order: Collapse(d.Value[stem].Where(w => shared.Contains(w.Table) && !OwnObject.Contains((stem, w.Table))))
                    )
                )
                .ToList();
            var shortest = orders.MinBy(o => o.Order.Count).Order;
            if (orders.Any(o => !o.Order.TakeLast(shortest.Count).SequenceEqual(shortest)))
            {
                failures.Add(stem + "\n" + string.Join("\n", orders.Select(o => $"  {o.Dialect, -6} {string.Join(" > ", o.Order)}")));
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Theory]
    [InlineData("INSERT INTO {{schema}}.events (a) SELECT 1; UPDATE {{schema}}.jobs_state SET a = 1 WHERE b = 2;", "events,jobs_state")]
    [InlineData("UPDATE r SET a = 1 FROM {{schema}}.jobs_state r WHERE b = 2;", "jobs_state")]
    [InlineData("UPDATE {{schema}}.lanes l SET last_position = l.last_position FROM k WHERE l.a = k.a;", "")]
    [InlineData("SELECT 1 FROM {{schema}}.jobs j FOR UPDATE; -- DELETE FROM {{schema}}.jobs", "")]
    [InlineData("INSERT INTO {{schema}}.tags (a) VALUES (1) ON CONFLICT (a) DO UPDATE SET b = 1;", "tags")]
    [InlineData("DELETE FROM {{schema}}.steps WHERE a = 1; DELETE FROM {{schema}}.jobs WHERE a = 1;", "steps,jobs")]
    public void The_scan_reads_the_writes_of_a_file(string sql, string tables) =>
        Assert.Equal(tables, string.Join(",", Writes(sql).Select(w => w.Table)));

    private static List<(string Table, bool Delete)> Writes(string sql)
    {
        var text = SqlCommentPolicyAssert.MaskStringsAndComments(sql);
        var writes = new List<(string, bool)>();
        foreach (Match m in Write().Matches(text))
        {
            var verb = m.Groups["verb"].Value;
            var statement = text[m.Index..(text.IndexOf(';', m.Index) is var end and >= 0 ? end : text.Length)];
            if (verb.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase))
            {
                if (NotAStatement().IsMatch(text[Math.Max(0, m.Index - 24)..m.Index]) || WrittenBack().IsMatch(statement))
                {
                    continue;
                }
            }

            var table = m.Groups["table"].Value;
            if (table.Length == 0)
            {
                // UPDATE r ... FROM {{schema}}.jobs_state r: the alias names the table further on.
                var aliased = Regex.Match(statement, @"\{\{schema\}\}\.(\w+)\s+(?:AS\s+)?" + m.Groups["alias"].Value + @"\b");
                if (!aliased.Success)
                {
                    continue;
                }
                table = aliased.Groups[1].Value;
            }

            writes.Add((table, verb.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase)));
        }

        return writes;
    }

    private static List<string> Collapse(IEnumerable<(string Table, bool Delete)> writes)
    {
        var order = new List<string>();
        foreach (var (table, delete) in writes)
        {
            var name = delete ? "delete " + table : table;
            if (order.Count == 0 || order[^1] != name)
            {
                order.Add(name);
            }
        }

        return order;
    }

    [GeneratedRegex(
        @"\b(?<verb>INSERT\s+INTO|MERGE\s+INTO|UPDATE|DELETE(?:\s+FROM)?)\s+(?:TOP\s*\([^)]*\)\s*)?(?:\{\{schema\}\}\.(?<table>\w+)|(?<alias>\w+)\b)",
        RegexOptions.IgnoreCase
    )]
    private static partial Regex Write();

    // FOR UPDATE locks, and DO UPDATE belongs to the INSERT before it.
    [GeneratedRegex(@"\b(?:FOR(?:\s+NO\s+KEY)?|DO)\s+$", RegexOptions.IgnoreCase)]
    private static partial Regex NotAStatement();

    [GeneratedRegex(@"\bSET\s+(?:\w+\.)?(?<column>\w+)\s*=\s*(?:\w+\.)?\k<column>\s+(?:FROM|WHERE)\b", RegexOptions.IgnoreCase)]
    private static partial Regex WrittenBack();
}
