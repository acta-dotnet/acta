using System.Text.Json;
using System.Text.RegularExpressions;
using Acta.Tests.Conformance.Postgres.Testing;
using Acta.Tests.Conformance.Sql;
using Acta.Tests.Conformance.Testing;
using Npgsql;
using Xunit;

namespace Acta.Tests.Conformance.Postgres.Features.Alerts;

/// <summary>
/// The plan <c>ListAlertableEvents</c> runs under <c>force_generic_plan</c>: the narrowed partial index
/// <c>ix_events_alertable</c> excludes first-attempt successes (<c>event_code = 11 AND execution_number = 1</c>),
/// and PostgreSQL's planner must match the <c>OR</c> filter to walk <c>ix_events_alertable</c> directly without
/// falling back to a sequential scan of <c>events</c>.
/// </summary>
public sealed partial class PgAlertableEventsPlanTests : ActaStorageTestBase<PgConformanceFixture>
{
    protected override bool OwnSchema => true;

    [Fact(DisplayName = "ListAlertableEvents uses ix_events_alertable under force_generic_plan with zero Seq Scan on events")]
    public async Task ListAlertableEvents_uses_ix_events_alertable_under_force_generic_plan()
    {
        Assert.SkipWhen(
            IntegrationConfig.PostgresServer != PgServer.PostgreSql,
            "Asserting PostgreSQL's generic partial-index planner requires native PostgreSQL."
        );

        var ct = TestContext.Current.CancellationToken;
        var defId = await Seeder.SeedJobDefinitionAsync(TestNamespaceId, "plan-alertable-def", AlertProfile.OnFailure, ct);
        var (jobId, _) = await Seeder.SeedJobAsync(TestNamespaceId, defId, ct: ct);

        await using var conn = new NpgsqlConnection(Schema.ConnectionString);
        await conn.OpenAsync(ct);
        var schema = Schema.SchemaName;

        // Seed 600 first-attempt successes (which stay out of ix_events_alertable) plus 2 alertable rows so the
        // cost model naturally prefers ix_events_alertable without disabling sequential scans.
        await using (var seed = conn.CreateCommand())
        {
            seed.CommandText = $"""
                INSERT INTO {schema}.events (
                    namespace_id, worker_id, created_at_utc, entity_code, entity_id,
                    event_code, definition_id, lineage_root_job_id, execution_number, duration_ms, wait_ms
                )
                SELECT
                    @ns, 1, TIMESTAMPTZ '2026-01-01T00:00:00Z' + (g * INTERVAL '1 second'), 4, @job,
                    11, @def, @job, 1, 5, 1
                FROM generate_series(1, 600) AS g;

                INSERT INTO {schema}.events (
                    namespace_id, worker_id, created_at_utc, entity_code, entity_id,
                    event_code, definition_id, lineage_root_job_id, execution_number, duration_ms, wait_ms
                )
                VALUES
                    (@ns, 1, TIMESTAMPTZ '2026-01-01T01:00:00Z', 4, @job, 9, @def, @job, 1, 5, 1),
                    (@ns, 1, TIMESTAMPTZ '2026-01-01T01:00:01Z', 4, @job, 11, @def, @job, 2, 5, 1);

                ANALYZE {schema}.events;
                ANALYZE {schema}.definitions;
                ANALYZE {schema}.jobs;
                """;
            seed.Parameters.AddWithValue("ns", TestNamespaceId);
            seed.Parameters.AddWithValue("job", jobId);
            seed.Parameters.AddWithValue("def", defId);
            await seed.ExecuteNonQueryAsync(ct);
        }

        var rawSql = ProviderSqlResources.Catalog("pg", schema).Load("ListAlertableEvents").Trim().TrimEnd(';');
        var preparedSql = ReplaceParams(rawSql);

        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var prep = conn.CreateCommand())
        {
            prep.Transaction = tx;
            prep.CommandText = $"""
                SET LOCAL plan_cache_mode = force_generic_plan;
                PREPARE list_alertable_plan_test (int4, timestamptz, timestamptz, bigint, bigint, int4) AS
                {preparedSql};
                """;
            await prep.ExecuteNonQueryAsync(ct);
        }

        string planJson;
        await using (var explain = conn.CreateCommand())
        {
            explain.Transaction = tx;
            explain.CommandText = $"""
                EXPLAIN (FORMAT JSON)
                EXECUTE list_alertable_plan_test (
                    {TestNamespaceId},
                    TIMESTAMPTZ '2026-01-02T00:00:00Z',
                    TIMESTAMPTZ '2025-12-31T00:00:00Z',
                    0::bigint,
                    0::bigint,
                    100
                );
                """;
            planJson = (string)(await explain.ExecuteScalarAsync(ct))!;
        }
        await tx.RollbackAsync(ct);

        using var doc = JsonDocument.Parse(planJson);
        var root = doc.RootElement[0].GetProperty("Plan");
        var nodes = Nodes(root).ToList();

        Assert.Contains(nodes, n => Text(n, "Index Name") == "ix_events_alertable");
        Assert.DoesNotContain(nodes, n => Text(n, "Node Type") == "Seq Scan" && Text(n, "Relation Name") == "events");
    }

    private static string ReplaceParams(string sql) =>
        ParamToken()
            .Replace(sql, static m => m.Value switch
                {
                    "@p_namespace_id" => "$1",
                    "@p_horizon_utc" => "$2",
                    "@p_cursor_utc" => "$3",
                    "@p_cursor_execution_number" => "$4",
                    "@p_cursor_event_id" => "$5",
                    "@p_alert_batch_size" => "$6",
                    _ => throw new InvalidOperationException($"Unexpected parameter {m.Value}"),
                });

    private static IEnumerable<JsonElement> Nodes(JsonElement node)
    {
        yield return node;
        if (node.TryGetProperty("Plans", out var children))
        {
            foreach (var child in children.EnumerateArray().SelectMany(Nodes))
            {
                yield return child;
            }
        }
    }

    private static string Text(JsonElement node, string property) =>
        node.TryGetProperty(property, out var value) ? value.GetString() ?? "" : "";

    [GeneratedRegex(@"@p_[a-z_]+")]
    private static partial Regex ParamToken();
}
