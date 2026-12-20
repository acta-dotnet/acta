using System.Text.Json;
using System.Text.RegularExpressions;
using Acta.Tests.Conformance.Postgres.Testing;
using Acta.Tests.Conformance.Sql;
using Acta.Tests.Conformance.Testing;
using Npgsql;
using Xunit;

namespace Acta.Tests.Conformance.Postgres.Features.Ledger;

/// <summary>
/// Live PostgreSQL <c>EXPLAIN</c> verification that clustering <c>events</c> on
/// <c>pk_events (namespace_id, created_at_utc, event_id)</c> lets both <c>ListEvents</c> (namespace timeline) and
/// <c>PurgeExpiredEvents</c> (retention scan and delete) seek <c>pk_events</c> directly without
/// <c>ix_events_namespace_created</c> and with zero <c>Seq Scan</c> on <c>events</c>.
/// </summary>
public sealed partial class PgEventsClusterPlanTests : ActaStorageTestBase<PgConformanceFixture>
{
    protected override bool OwnSchema => true;

    [Fact(DisplayName = "ListEvents and PurgeExpiredEvents seek pk_events on PostgreSQL with zero Seq Scan on events")]
    public async Task ListEvents_and_PurgeExpiredEvents_seek_pk_events()
    {
        Assert.SkipWhen(
            IntegrationConfig.PostgresServer != PgServer.PostgreSql,
            "Asserting PostgreSQL's pk_events query plans requires native PostgreSQL."
        );

        var ct = TestContext.Current.CancellationToken;
        var defId = await Seeder.SeedJobDefinitionAsync(TestNamespaceId, "plan-events-cluster-def", AlertProfile.OnFailure, ct);
        var (jobId, _) = await Seeder.SeedJobAsync(TestNamespaceId, defId, ct: ct);
        var (parentId, _) = await Seeder.SeedJobAsync(TestNamespaceId, defId, ct: ct);
        var (firstChildId, _) = await Seeder.SeedJobAsync(TestNamespaceId, defId, ct: ct);
        var (secondChildId, _) = await Seeder.SeedJobAsync(TestNamespaceId, defId, ct: ct);

        await using var conn = new NpgsqlConnection(Schema.ConnectionString);
        await conn.OpenAsync(ct);
        var schema = Schema.SchemaName;

        // Seed 600 events across the test namespace and the reserved sys namespace plus a couple of worker lifecycle
        // events so the planner genuinely prefers pk_events and ix_events_entity_timeline without disabling seqscans.
        await using (var seed = conn.CreateCommand())
        {
            seed.CommandText = $"""
                INSERT INTO {schema}.events (
                    namespace_id, worker_id, created_at_utc, entity_code, entity_id,
                    event_code, definition_id, lineage_root_job_id, execution_number, duration_ms, wait_ms
                )
                SELECT
                    CASE WHEN g % 2 = 0 THEN @ns ELSE 1 END,
                    CASE WHEN g % 4 = 0 THEN 1 ELSE 2 END,
                    TIMESTAMPTZ '2026-01-01T00:00:00Z' + (g * INTERVAL '1 second'),
                    4,
                    @job,
                    CASE WHEN g = 2 THEN 30 ELSE 11 END,
                    @def,
                    CASE WHEN g <= 5 THEN @job ELSE @job + g END,
                    1,
                    5,
                    1
                FROM generate_series(1, 600) AS g;

                INSERT INTO {schema}.events (
                    namespace_id, worker_id, created_at_utc, entity_code, entity_id, event_code
                )
                VALUES
                    (@ns, 1, TIMESTAMPTZ '2026-01-01T00:00:00Z', 7, 1, 47),
                    (@ns, 1, TIMESTAMPTZ '2026-01-01T00:10:00Z', 7, 1, 48);

                UPDATE {schema}.jobs SET parent_job_id = @parent, lineage_root_job_id = @parent WHERE job_id IN (@child1, @child2);

                INSERT INTO {schema}.events (
                    namespace_id, worker_id, created_at_utc, entity_code, entity_id, event_code, lineage_root_job_id, execution_number
                )
                SELECT @ns, 1, TIMESTAMPTZ '2026-01-02T00:00:00Z' + (g * INTERVAL '1 second'), 4, ids.id, 11, @parent, 1
                FROM generate_series(1, 10) AS g
                CROSS JOIN (VALUES (@parent), (@child1), (@child2)) AS ids (id);

                ANALYZE {schema}.events;
                ANALYZE {schema}.namespaces;
                ANALYZE {schema}.definitions;
                ANALYZE {schema}.jobs;
                ANALYZE {schema}.tenants;
                ANALYZE {schema}.workers;
                ANALYZE {schema}.alerts;
                ANALYZE {schema}.calendars;
                """;
            seed.Parameters.AddWithValue("ns", TestNamespaceId);
            seed.Parameters.AddWithValue("job", jobId);
            seed.Parameters.AddWithValue("def", defId);
            seed.Parameters.AddWithValue("parent", parentId);
            seed.Parameters.AddWithValue("child1", firstChildId);
            seed.Parameters.AddWithValue("child2", secondChildId);
            await seed.ExecuteNonQueryAsync(ct);
        }

        // 1. ListEvents first statement (paged namespace timeline in DESC order) must walk pk_events backward.
        var listSql = ProviderSqlResources
            .Catalog("pg", schema)
            .Load("ListEvents")
            .ReplaceLineEndings("\n")
            .Split(";\n")[0]
            .Trim()
            .TrimEnd(';');
        var listPlanJson = await ExplainListEventsAsync(conn, listSql, TestNamespace, ct: ct);
        using (var listDoc = JsonDocument.Parse(listPlanJson))
        {
            var nodes = Nodes(listDoc.RootElement[0].GetProperty("Plan")).ToList();
            Assert.Contains(nodes, n => Text(n, "Index Name") == "pk_events");
            Assert.DoesNotContain(nodes, n => Text(n, "Node Type") == "Seq Scan" && Text(n, "Relation Name") == "events");
        }

        // 2. WorkerDetail query (Worker + EventCode = WorkerStarted, narrowed by ListEventsHandler to
        //    entity_code = Worker, entity_id = worker_id, namespace = worker.JobNamespace) must seek ix_events_entity_timeline.
        var workerLifecyclePlanJson = await ExplainListEventsAsync(
            conn,
            listSql,
            TestNamespace,
            workerId: 1,
            eventCode: EventCode.WorkerStarted,
            entity: EntityKind.Worker,
            entityId: 1,
            take: 20,
            ct: ct
        );
        using (var lifecycleDoc = JsonDocument.Parse(workerLifecyclePlanJson))
        {
            var nodes = Nodes(lifecycleDoc.RootElement[0].GetProperty("Plan")).ToList();
            Assert.Contains(nodes, n => Text(n, "Index Name") is "ix_events_entity_timeline" or "ix_events_namespace_timeline");
            Assert.DoesNotContain(nodes, n => Text(n, "Node Type") == "Seq Scan" && Text(n, "Relation Name") == "events");
        }

        // 3. General Worker-filtered query (auto-scoped by ListEventsHandler to worker.JobNamespace) must seek pk_events.
        var workerTimelinePlanJson = await ExplainListEventsAsync(conn, listSql, TestNamespace, workerId: 1, take: 20, ct: ct);
        using (var workerDoc = JsonDocument.Parse(workerTimelinePlanJson))
        {
            var nodes = Nodes(workerDoc.RootElement[0].GetProperty("Plan")).ToList();
            Assert.Contains(nodes, n => Text(n, "Index Name") == "pk_events");
            Assert.DoesNotContain(nodes, n => Text(n, "Node Type") == "Seq Scan" && Text(n, "Relation Name") == "events");
        }

        // 4. Filtered by namespace + rare event_code must seek ix_events_namespace_timeline.
        var codeTimelinePlanJson = await ExplainListEventsAsync(
            conn,
            listSql,
            TestNamespace,
            eventCode: EventCode.NamespaceSuspended,
            take: 20,
            ct: ct
        );
        using (var codeDoc = JsonDocument.Parse(codeTimelinePlanJson))
        {
            var nodes = Nodes(codeDoc.RootElement[0].GetProperty("Plan")).ToList();
            Assert.Contains(nodes, n => Text(n, "Index Name") == "ix_events_namespace_timeline");
            Assert.DoesNotContain(nodes, n => Text(n, "Node Type") == "Seq Scan" && Text(n, "Relation Name") == "events");
        }

        // 5. PurgeExpiredEvents (CTE staging + DELETE) must walk pk_events forward and delete by pk_events.
        var purgeSql = ProviderSqlResources.Catalog("pg", schema).Load("PurgeExpiredEvents").Trim().TrimEnd(';');
        var purgePlanJson = await ExplainPurgeEventsAsync(conn, purgeSql, TestNamespaceId, ct);
        using (var purgeDoc = JsonDocument.Parse(purgePlanJson))
        {
            var nodes = Nodes(purgeDoc.RootElement[0].GetProperty("Plan")).ToList();
            Assert.True(
                nodes.Count(n => Text(n, "Index Name") == "pk_events") >= 2,
                $"Expected pk_events to serve both staging scan and DELETE in PurgeExpiredEvents:\n{purgePlanJson}"
            );
            Assert.DoesNotContain(nodes, n => Text(n, "Node Type") == "Seq Scan" && Text(n, "Relation Name") == "events");
        }

        // 6. One job's timeline, alone and with its direct children, seeks ix_events_entity_timeline. The seed above gives
        //    one job nearly every event, where a ledger holds a few events for each of many jobs: this insert makes it so,
        //    since the children's ids are not known when the statement is planned and their share of the table is
        //    estimated from the events of an average job. It runs here, after the reads above, whose plans stand on the
        //    first seed's statistics.
        await using (var manyJobs = conn.CreateCommand())
        {
            manyJobs.CommandText = $"""
                INSERT INTO {schema}.events (
                    namespace_id, worker_id, created_at_utc, entity_code, entity_id,
                    event_code, definition_id, lineage_root_job_id, execution_number, duration_ms, wait_ms
                )
                SELECT
                    1, 1, TIMESTAMPTZ '2026-01-03T00:00:00Z' + (g * INTERVAL '1 second'), 4, 9000000000 + g / 4,
                    11, @def, 9000000000 + g / 4, 1, 5, 1
                FROM generate_series(1, 4000) AS g;

                ANALYZE {schema}.events;
                """;
            manyJobs.Parameters.AddWithValue("def", defId);
            await manyJobs.ExecuteNonQueryAsync(ct);
        }

        // The one job is sought by the one id, as it was before the list took children: the children arm is gone from
        // the plan.
        var jobTimelinePlanJson = await ExplainListEventsAsync(conn, listSql, null, take: 20, jobId: parentId, ct: ct);
        using (var jobDoc = JsonDocument.Parse(jobTimelinePlanJson))
        {
            var nodes = Nodes(jobDoc.RootElement[0].GetProperty("Plan")).ToList();
            var seek = Assert.Single(nodes, n => Text(n, "Index Name") == "ix_events_entity_timeline");
            Assert.DoesNotContain("ANY", Text(seek, "Index Cond"), StringComparison.Ordinal);
            Assert.DoesNotContain(nodes, n => Text(n, "Subplan Name").Length > 0);
            Assert.DoesNotContain(nodes, n => Text(n, "Node Type") == "Seq Scan" && Text(n, "Relation Name") == "events");
        }

        // The job with its direct children seeks the same index by the list of their ids, and sorts what it read.
        var familyPlanJson = await ExplainListEventsAsync(conn, listSql, null, take: 20, jobId: parentId, includeChildren: true, ct: ct);
        using (var familyDoc = JsonDocument.Parse(familyPlanJson))
        {
            var nodes = Nodes(familyDoc.RootElement[0].GetProperty("Plan")).ToList();
            var seek = Assert.Single(nodes, n => Text(n, "Index Name") == "ix_events_entity_timeline");
            Assert.Contains("entity_id = ANY", Text(seek, "Index Cond"), StringComparison.Ordinal);
            Assert.DoesNotContain(nodes, n => Text(n, "Node Type") == "Seq Scan" && Text(n, "Relation Name") == "events");
        }
    }

    private static async Task<string> ExplainListEventsAsync(
        NpgsqlConnection conn,
        string sql,
        string? namespaceName,
        int? workerId = null,
        EventCode? eventCode = null,
        EntityKind? entity = null,
        long? entityId = null,
        int take = 50,
        long? jobId = null,
        bool includeChildren = false,
        CancellationToken ct = default
    )
    {
        var bound = ParamToken()
            .Replace(sql, m => m.Value switch
                {
                    "@p_namespace_name" => namespaceName is null ? "NULL::varchar" : $"'{namespaceName}'::varchar",
                    "@p_take" => take.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "@p_worker_id" => workerId is { } w
                        ? $"{w.ToString(System.Globalization.CultureInfo.InvariantCulture)}::int4"
                        : "NULL::int4",
                    "@p_event_code" => eventCode is { } ev
                        ? $"{((byte)ev).ToString(System.Globalization.CultureInfo.InvariantCulture)}::smallint"
                        : "NULL::smallint",
                    "@p_entity_code" => entity is { } ent
                        ? $"{((byte)ent).ToString(System.Globalization.CultureInfo.InvariantCulture)}::smallint"
                        : "NULL::smallint",
                    "@p_entity_id" => entityId is { } eid
                        ? $"{eid.ToString(System.Globalization.CultureInfo.InvariantCulture)}::bigint"
                        : "NULL::bigint",
                    "@p_job_id" => jobId is { } id
                        ? $"{id.ToString(System.Globalization.CultureInfo.InvariantCulture)}::bigint"
                        : "NULL::bigint",
                    "@p_include_children" => includeChildren ? "TRUE" : "NULL::boolean",
                    "@p_cursor_id" => "NULL::bigint",
                    "@p_definition_id" or "@p_tenant_id" => "NULL::int4",
                    "@p_tenant_name" => "NULL::varchar",
                    "@p_created_from_utc" or "@p_created_to_utc" or "@p_cursor_created_at_utc" => "NULL::timestamptz",
                    _ => throw new InvalidOperationException($"Unexpected ListEvents parameter {m.Value}"),
                });
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "EXPLAIN (FORMAT JSON) " + bound;
        return (string)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private static async Task<string> ExplainPurgeEventsAsync(NpgsqlConnection conn, string sql, int namespaceId, CancellationToken ct)
    {
        var preparedSql = ParamToken()
            .Replace(sql, static m => m.Value switch
                {
                    "@p_namespace_id" => "$1",
                    "@p_cutoff_utc" => "$2",
                    "@p_after_created_utc" => "$3",
                    "@p_after_event_id" => "$4",
                    "@p_protected_job_ids" => "$5",
                    "@p_batch_size" => "$6",
                    _ => throw new InvalidOperationException($"Unexpected PurgeExpiredEvents parameter {m.Value}"),
                });
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var prep = conn.CreateCommand())
        {
            prep.Transaction = tx;
            prep.CommandText = $"""
                SET LOCAL plan_cache_mode = force_generic_plan;
                PREPARE purge_events_plan_test (int4, timestamptz, timestamptz, bigint, text, int4) AS
                {preparedSql};
                """;
            await prep.ExecuteNonQueryAsync(ct);
        }
        await using var explain = conn.CreateCommand();
        explain.Transaction = tx;
        explain.CommandText = $"""
            EXPLAIN (FORMAT JSON)
            EXECUTE purge_events_plan_test (
                {namespaceId},
                TIMESTAMPTZ '2026-01-01T00:05:00Z',
                TIMESTAMPTZ '2025-12-31T00:00:00Z',
                0::bigint,
                NULL::text,
                2000
            );
            """;
        var plan = (string)(await explain.ExecuteScalarAsync(ct))!;
        await tx.RollbackAsync(ct);
        return plan;
    }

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
