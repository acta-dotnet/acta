using System.Reflection;
using System.Text.RegularExpressions;
using Acta.Tests.Conformance.Sql;
using Xunit;

namespace Acta.Tests.Conformance;

/// <summary>
/// Alertable events are read from filtered indexes: one on PostgreSQL and SQLite, two on SQL Server, whose filtered
/// indexes take no OR. SQLite takes a filtered index only for a query that repeats the filter term for term with its IN
/// list in the same order. Each provider's read restates the filters of its own indexes as they declare them.
/// </summary>
public sealed partial class AlertableIndexFilterTests
{
    [Theory]
    [InlineData("pg")]
    [InlineData("mssql")]
    [InlineData("sqlite")]
    public void The_alertable_events_read_restates_its_alertable_index_filters(string dialect)
    {
        var sql = ProviderSqlResources.Read(dialect, "ListAlertableEvents");
        var read = Whitespace().Replace(Alias().Replace(Comment().Replace(sql, ""), ""), " ");
        var indexes = typeof(EventEntity)
            .GetCustomAttributes<DbIndexAttribute>()
            .Where(i => i.Name.StartsWith("ix_events_alertable", StringComparison.Ordinal) && i.Dialects?.Contains(dialect) != false)
            .ToList();

        Assert.NotEmpty(indexes);
        foreach (var index in indexes)
        {
            Assert.Contains(index.Filter!, read, StringComparison.Ordinal);
        }
    }

    [GeneratedRegex(@"\s*/\*.*?\*/|--[^\n]*")]
    private static partial Regex Comment();

    [GeneratedRegex(@"\be\.")]
    private static partial Regex Alias();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
