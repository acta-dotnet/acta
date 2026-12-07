using System.Reflection;
using System.Text.RegularExpressions;
using Acta.Tests.Conformance.Sql;
using Xunit;

namespace Acta.Tests.Conformance;

/// <summary>
/// Alertable events are read from <c>ix_events_alertable</c>, a filtered index, and SQLite takes a filtered index only
/// for a query that repeats the filter term for term with its IN list in the same order. Each provider's read restates
/// the filter as the index declares it.
/// </summary>
public sealed partial class AlertableIndexFilterTests
{
    [Theory]
    [InlineData("pg")]
    [InlineData("mssql")]
    [InlineData("sqlite")]
    public void The_alertable_events_read_restates_the_alertable_index_filter(string dialect)
    {
        var index = typeof(EventEntity).GetCustomAttributes<DbIndexAttribute>().Single(i => i.Name == "ix_events_alertable");
        var filter = dialect == "mssql" ? (index.SqlServerFilter ?? index.Filter) : index.Filter;
        var sql = ProviderSqlResources.Read(dialect, "ListAlertableEvents");

        var read = Whitespace().Replace(Alias().Replace(Comment().Replace(sql, ""), ""), " ");

        Assert.Contains(filter!, read, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"\s*/\*.*?\*/|--[^\n]*")]
    private static partial Regex Comment();

    [GeneratedRegex(@"\be\.")]
    private static partial Regex Alias();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
