using Acta.Tests.Conformance.Sql;
using Acta.Tests.Conformance.Sqlite.Testing;
using Acta.Tests.Conformance.Testing;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Acta.Tests.Conformance.Sqlite.Features.Ledger;

/// <summary>
/// Confirms SQLite keeps <c>ix_events_namespace_created</c> (because SQLite folds <c>event_id</c> inline as its
/// rowid PK) and uses it to seek expired events in <c>PurgeExpiredEvents</c> without scanning <c>events</c>.
/// </summary>
public sealed class SqliteEventsClusterPlanTests : ActaStorageTestBase<SqliteConformanceFixture>
{
    [Fact(DisplayName = "PurgeExpiredEvents searches ix_events_namespace_created on SQLite without scanning events")]
    public async Task PurgeExpiredEvents_searches_ix_events_namespace_created()
    {
        var ct = TestContext.Current.CancellationToken;
        var defId = await Seeder.SeedJobDefinitionAsync(TestNamespaceId, "sqlite-events-purge-plan", AlertProfile.OnFailure, ct);
        var (jobId, _) = await Seeder.SeedJobAsync(TestNamespaceId, defId, ct: ct);

        await using var conn = new SqliteConnection(SqliteIntegrationSchema.BootstrappedConnectionString);
        await conn.OpenAsync(ct);

        var eventsTable = SqliteIntegrationSchema.InFile("events");
        await using (var seed = conn.CreateCommand())
        {
            seed.CommandText = $"""
                WITH RECURSIVE cnt(n) AS (
                    SELECT 1
                    UNION ALL
                    SELECT n + 1 FROM cnt WHERE n < 500
                )
                INSERT INTO {eventsTable} (
                    namespace_id, worker_id, created_at_utc, entity_code, entity_id,
                    event_code, definition_id, lineage_root_job_id, execution_number, duration_ms, wait_ms
                )
                SELECT @ns, 1, 1767225600000 + n * 1000, 4, @job, 11, @def, @job, 1, 5, 1
                FROM cnt;

                ANALYZE {eventsTable};
                """;
            seed.Parameters.AddWithValue("@ns", TestNamespaceId);
            seed.Parameters.AddWithValue("@job", jobId);
            seed.Parameters.AddWithValue("@def", defId);
            await seed.ExecuteNonQueryAsync(ct);
        }

        // Extract the SELECT inside CREATE TEMP TABLE _purge_events AS SELECT ...;
        var fullSql = ProviderSqlResources.Catalog("sqlite", IntegrationConfig.TestSchemaName).Load("PurgeExpiredEvents");
        var selectStart = fullSql.IndexOf("SELECT e.event_id", StringComparison.Ordinal);
        var selectEnd = fullSql.IndexOf("LIMIT @p_batch_size;", selectStart, StringComparison.Ordinal) + "LIMIT @p_batch_size".Length;
        var selectSql = fullSql[selectStart..selectEnd];

        var plan = new List<string>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "EXPLAIN QUERY PLAN " + selectSql;
            cmd.Parameters.AddWithValue("@p_namespace_id", TestNamespaceId);
            cmd.Parameters.AddWithValue("@p_cutoff_utc", 1767225900000L);
            cmd.Parameters.AddWithValue("@p_after_created_utc", 0L);
            cmd.Parameters.AddWithValue("@p_after_event_id", 0L);
            cmd.Parameters.AddWithValue("@p_protected_job_ids", DBNull.Value);
            cmd.Parameters.AddWithValue("@p_batch_size", 2000);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                plan.Add(reader.GetString(3));
            }
        }

        var summary = "Plan:\n" + string.Join("\n", plan);
        var expectedIndex = SqliteIntegrationSchema.InFile("ix_events_namespace_created");
        Assert.True(plan.Any(row => row.Contains(expectedIndex, StringComparison.Ordinal)), summary);
        Assert.False(plan.Any(row => row.StartsWith("SCAN e", StringComparison.Ordinal)), summary);
    }
}
