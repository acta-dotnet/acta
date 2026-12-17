using Acta.Tests.Conformance.Sql;
using Acta.Tests.Conformance.Sqlite.Testing;
using Acta.Tests.Conformance.Testing;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Acta.Tests.Conformance.Sqlite.Features.Alerts;

/// <summary>
/// The query plan of <c>ListAlertableEvents</c> on SQLite: the narrowed partial index <c>ix_events_alertable</c>
/// excludes first-attempt successes (<c>event_code = 11 AND execution_number = 1</c>), and SQLite's planner must
/// still match the restated <c>OR</c> filter to search <c>ix_events_alertable</c> directly without scanning <c>events</c>.
/// </summary>
public sealed class SqliteAlertableEventsPlanTests : ActaStorageTestBase<SqliteConformanceFixture>
{
    [Fact(DisplayName = "ListAlertableEvents searches the narrowed partial ix_events_alertable index without scanning events")]
    public async Task ListAlertableEvents_searches_narrowed_ix_events_alertable()
    {
        var ct = TestContext.Current.CancellationToken;
        var defId = await Seeder.SeedJobDefinitionAsync(TestNamespaceId, "sqlite-alertable-plan-def", AlertProfile.OnFailure, ct);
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

                INSERT INTO {eventsTable} (
                    namespace_id, worker_id, created_at_utc, entity_code, entity_id,
                    event_code, definition_id, lineage_root_job_id, execution_number, duration_ms, wait_ms
                )
                VALUES
                    (@ns, 1, 1767229200000, 4, @job, 9, @def, @job, 1, 5, 1),
                    (@ns, 1, 1767229201000, 4, @job, 11, @def, @job, 2, 5, 1);

                ANALYZE {eventsTable};
                """;
            seed.Parameters.AddWithValue("@ns", TestNamespaceId);
            seed.Parameters.AddWithValue("@job", jobId);
            seed.Parameters.AddWithValue("@def", defId);
            await seed.ExecuteNonQueryAsync(ct);
        }

        var sql = ProviderSqlResources.Catalog("sqlite", IntegrationConfig.TestSchemaName).Load("ListAlertableEvents");
        var plan = new List<string>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
            cmd.Parameters.AddWithValue("@p_namespace_id", TestNamespaceId);
            cmd.Parameters.AddWithValue("@p_horizon_utc", 1767312000000L);
            cmd.Parameters.AddWithValue("@p_cursor_utc", 1767139200000L);
            cmd.Parameters.AddWithValue("@p_cursor_execution_number", 0L);
            cmd.Parameters.AddWithValue("@p_cursor_event_id", 0L);
            cmd.Parameters.AddWithValue("@p_alert_batch_size", 100);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                plan.Add(reader.GetString(3));
            }
        }

        var summary = "Plan:\n" + string.Join("\n", plan);
        var expectedIndex = SqliteIntegrationSchema.InFile("ix_events_alertable");
        Assert.True(plan.Any(row => row.Contains(expectedIndex, StringComparison.Ordinal)), summary);
        Assert.False(plan.Any(row => row.StartsWith("SCAN e", StringComparison.Ordinal)), summary);
    }
}
