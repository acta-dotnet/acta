using System.Text.RegularExpressions;
using Acta.Tests.Conformance.Sql;
using Xunit;

namespace Acta.Tests.Storage;

/// <summary>
/// The retention job's job sweep names every table that holds a job's rows, so a table added to a job is deleted with it.
/// </summary>
public sealed partial class JobPurgeTablesTests
{
    // A lock's job_id names the job holding it, and the lock goes with its own expiry, so the job sweep does not delete it.
    private static readonly string[] NotOwned = ["locks"];

    [Theory]
    [InlineData("pg")]
    [InlineData("mssql")]
    [InlineData("sqlite")]
    public void The_job_sweep_deletes_every_table_that_holds_a_jobs_rows(string dialect)
    {
        string[] owned =
        [
            .. ActaEntitySchema
                .Entities.Where(e => e.Columns.Any(c => c.Name == "job_id"))
                .Select(e => e.TableName)
                .Except(NotOwned, StringComparer.Ordinal),
            "tags",
        ];
        Assert.Contains("steps", owned);

        var deleted = DeleteTarget()
            .Matches(SqlCommentPolicyAssert.MaskStringsAndComments(ProviderSqlResources.Read(dialect, "PurgeExpiredJobs")))
            .Select(m => m.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);
        Assert.True(
            owned.All(deleted.Contains),
            $"PurgeExpiredJobs.{dialect}.sql deletes from none of {string.Join(", ", owned.Except(deleted))}."
        );
    }

    [GeneratedRegex(@"\bDELETE\s+(?:\w+\s+)?FROM\s+\{\{schema\}\}\.(\w+)", RegexOptions.IgnoreCase)]
    private static partial Regex DeleteTarget();
}
