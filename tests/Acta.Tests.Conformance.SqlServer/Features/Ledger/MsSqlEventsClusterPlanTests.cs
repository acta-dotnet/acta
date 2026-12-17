using System.Data;
using System.Xml.Linq;
using Acta.Tests.Conformance.Sql;
using Acta.Tests.Conformance.SqlServer.Testing;
using Acta.Tests.Conformance.Testing;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Acta.Tests.Conformance.SqlServer.Features.Ledger;

/// <summary>
/// Live SQL Server verification that <c>events</c> clusters by
/// <c>pk_events (worker_id, namespace_id, created_at_utc, event_id)</c> with <c>ROW</c> compression, <c>OPTIMIZE_FOR_SEQUENTIAL_KEY = ON</c>, and <c>LOCK_ESCALATION = DISABLE</c>, keeps
/// ROW-compressed <c>ix_events_namespace_created</c> for namespace timelines and retention staging, and executes both
/// <c>ListEvents</c> and <c>PurgeExpiredEvents</c> via direct seeks with zero scans on <c>events</c>.
/// </summary>
public sealed class MsSqlEventsClusterPlanTests : ActaStorageTestBase<SqlServerConformanceFixture>
{
    private static readonly XNamespace Showplan = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    protected override bool OwnSchema => true;

    [Fact(DisplayName = "events clusters by worker_id and ListEvents and PurgeExpiredEvents seek without scanning events")]
    public async Task Events_cluster_and_plans_seek_without_scans()
    {
        var ct = TestContext.Current.CancellationToken;
        var defId = await Seeder.SeedJobDefinitionAsync(TestNamespaceId, "mssql-events-cluster-def", AlertProfile.OnFailure, ct);
        var (parentId, _) = await Seeder.SeedJobAsync(TestNamespaceId, defId, ct: ct);
        var (childId, _) = await Seeder.SeedJobAsync(TestNamespaceId, defId, ct: ct);

        await using var conn = new SqlConnection(Schema.ConnectionString);
        await conn.OpenAsync(ct);
        var schema = Schema.SchemaName;

        // 1. Verify live physical metadata on events: clustered key, NCI key/direction, sequential key, ROW compression, lock escalation.
        await AssertPhysicalMetadataAsync(conn, schema, ct);

        // The schema outlives a run, so the table is emptied first. The namespace read holds one event in fifty of a table
        // large enough that scanning it costs more than seeking, as in a ledger with history. The events name a job that
        // has no row in jobs: step 5 says why.
        await using (var seed = conn.CreateCommand())
        {
            seed.CommandText = $"""
                DELETE FROM {schema}.events;

                WITH nums AS (
                    SELECT TOP (4000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                    FROM sys.all_columns a
                    CROSS JOIN sys.all_columns b
                )
                INSERT INTO {schema}.events (
                    namespace_id, worker_id, created_at_utc, entity_code, entity_id,
                    event_code, definition_id, lineage_root_job_id, execution_number, duration_ms, wait_ms
                )
                SELECT
                    CASE WHEN n % 50 = 0 THEN @ns ELSE 1 END,
                    (n % 4) + 1,
                    DATEADD(SECOND, n, CAST('2026-01-01T00:00:00' AS DATETIME2(3))),
                    4,
                    8000000000,
                    11,
                    @def,
                    8000000000,
                    1,
                    5,
                    1
                FROM nums;

                UPDATE STATISTICS {schema}.events WITH FULLSCAN;
                """;
            seed.Parameters.AddWithValue("@ns", TestNamespaceId);
            seed.Parameters.AddWithValue("@def", defId);
            await seed.ExecuteNonQueryAsync(ct);
        }

        // 2. ListEvents (namespace timeline DESC) must seek ix_events_namespace_created with zero scans on events.
        var listSql =
            ProviderSqlResources.Catalog("mssql", schema).Load("ListEvents").ReplaceLineEndings("\n").Split("OPTION (RECOMPILE);\n")[0]
            + "OPTION (RECOMPILE);";

        var listPlans = await CaptureListEventsPlansAsync(conn, listSql, TestNamespace, workerId: null, ct);
        AssertNoEventsScan(listPlans);
        AssertHasEventsSeek(listPlans, "[ix_events_namespace_created]");

        // 3. ListEvents (worker-filtered timeline) must seek pk_events or ix_events_namespace_created with zero scans on events.
        var workerPlans = await CaptureListEventsPlansAsync(conn, listSql, TestNamespace, workerId: 1, ct);
        AssertNoEventsScan(workerPlans);
        Assert.True(
            HasEventsSeek(workerPlans, "[pk_events]") || HasEventsSeek(workerPlans, "[ix_events_namespace_created]"),
            $"Expected worker-filtered ListEvents to seek pk_events or ix_events_namespace_created:\n{FormatPlans(workerPlans)}"
        );

        // 4. PurgeExpiredEvents must seek ix_events_namespace_created for staging and pk_events for DELETE with zero scans on events.
        var purgeSql = ProviderSqlResources.Catalog("mssql", schema).Load("PurgeExpiredEvents");
        var purgePlans = await CapturePurgeEventsPlansAsync(conn, purgeSql, TestNamespaceId, ct);
        AssertNoEventsScan(purgePlans);
        AssertHasEventsSeek(purgePlans, "[ix_events_namespace_created]");
        AssertHasEventsSeek(purgePlans, "[pk_events]");

        // 5. One job's timeline, alone and with its direct children, seeks ix_events_entity_timeline with zero scans on events.
        //    Its rows are seeded here, after the reads above, whose plans stand on the first seed's statistics. The
        //    children's ids are not known when the statement is planned, so their share of the table is estimated from the
        //    events of an average row of jobs. A ledger holds a few events for each of many jobs: the second insert makes
        //    it so, and the first seed's events name no row of jobs, where one of the three jobs here holding them would
        //    make the average job a third of the table and the plan a scan.
        await using (var family = conn.CreateCommand())
        {
            family.CommandText = $"""
                UPDATE {schema}.jobs SET parent_job_id = @parent WHERE job_id = @child;

                INSERT INTO {schema}.events (
                    namespace_id, worker_id, created_at_utc, entity_code, entity_id,
                    event_code, definition_id, lineage_root_job_id, execution_number, duration_ms, wait_ms
                )
                SELECT @ns, 1, DATEADD(SECOND, g.n, CAST('2026-01-02T00:00:00' AS DATETIME2(3))), 4, ids.id, 11, @def, @parent, 1, 5, 1
                FROM (VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10)) AS g (n)
                CROSS JOIN (VALUES (@parent), (@child)) AS ids (id);

                WITH nums AS (
                    SELECT TOP (4000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                    FROM sys.all_columns a
                    CROSS JOIN sys.all_columns b
                )
                INSERT INTO {schema}.events (
                    namespace_id, worker_id, created_at_utc, entity_code, entity_id,
                    event_code, definition_id, lineage_root_job_id, execution_number, duration_ms, wait_ms
                )
                SELECT
                    1, 1, DATEADD(SECOND, n, CAST('2026-01-03T00:00:00' AS DATETIME2(3))), 4, 9000000000 + n / 4,
                    11, @def, 9000000000 + n / 4, 1, 5, 1
                FROM nums;

                UPDATE STATISTICS {schema}.events WITH FULLSCAN;
                """;
            family.Parameters.AddWithValue("@ns", TestNamespaceId);
            family.Parameters.AddWithValue("@def", defId);
            family.Parameters.AddWithValue("@parent", parentId);
            family.Parameters.AddWithValue("@child", childId);
            await family.ExecuteNonQueryAsync(ct);
        }

        var jobPlans = await CaptureListEventsPlansAsync(conn, listSql, namespaceName: null, workerId: null, ct, jobId: parentId);
        AssertNoEventsScan(jobPlans);
        AssertHasEventsSeek(jobPlans, "[ix_events_entity_timeline]");

        var familyPlans = await CaptureListEventsPlansAsync(
            conn,
            listSql,
            namespaceName: null,
            workerId: null,
            ct,
            jobId: parentId,
            includeChildren: true
        );
        AssertNoEventsScan(familyPlans);
        AssertHasEventsSeek(familyPlans, "[ix_events_entity_timeline]");
    }

    private static async Task AssertPhysicalMetadataAsync(SqlConnection conn, string schema, CancellationToken ct)
    {
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT lock_escalation_desc
                FROM sys.tables
                WHERE object_id = OBJECT_ID(N'{schema}.events');
                """;
            var lockEscalation = (string?)await cmd.ExecuteScalarAsync(ct);
            Assert.Equal("DISABLE", lockEscalation);
        }

        var pkCols = await ReadIndexKeyColumnsAsync(conn, schema, "pk_events", ct);
        Assert.Equal([("worker_id", false), ("namespace_id", false), ("created_at_utc", false), ("event_id", false)], pkCols);

        var nsCreatedCols = await ReadIndexKeyColumnsAsync(conn, schema, "ix_events_namespace_created", ct);
        Assert.Equal([("namespace_id", false), ("created_at_utc", true), ("event_id", true)], nsCreatedCols);

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT i.name, i.type_desc, i.optimize_for_sequential_key, p.data_compression_desc
                FROM sys.indexes i
                JOIN sys.partitions p
                    ON p.object_id = i.object_id AND p.index_id = i.index_id AND p.partition_number = 1
                WHERE i.object_id = OBJECT_ID(N'{schema}.events')
                    AND i.name IN (N'pk_events', N'ix_events_namespace_created');
                """;
            var rows = new Dictionary<string, (string Type, bool SeqKey, string Compression)>(StringComparer.Ordinal);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                rows[reader.GetString(0)] = (reader.GetString(1), reader.GetBoolean(2), reader.GetString(3));
            }

            Assert.Equal(("CLUSTERED", true, "ROW"), rows["pk_events"]);
            Assert.Equal(("NONCLUSTERED", true, "ROW"), rows["ix_events_namespace_created"]);
        }
    }

    private static async Task<List<(string Column, bool IsDescending)>> ReadIndexKeyColumnsAsync(
        SqlConnection conn,
        string schema,
        string indexName,
        CancellationToken ct
    )
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT c.name, ic.is_descending_key
            FROM sys.indexes i
            JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE i.object_id = OBJECT_ID(N'{schema}.events')
                AND i.name = @index_name
                AND ic.is_included_column = 0
                AND ic.key_ordinal > 0
            ORDER BY ic.key_ordinal;
            """;
        cmd.Parameters.AddWithValue("@index_name", indexName);
        var cols = new List<(string, bool)>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            cols.Add((reader.GetString(0), reader.GetBoolean(1)));
        }
        return cols;
    }

    private static async Task<List<XDocument>> CaptureListEventsPlansAsync(
        SqlConnection conn,
        string sql,
        string? namespaceName,
        int? workerId,
        CancellationToken ct,
        long? jobId = null,
        bool includeChildren = false
    )
    {
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        await using (var stat = new SqlCommand("SET STATISTICS XML ON", conn, tx))
        {
            await stat.ExecuteNonQueryAsync(ct);
        }

        await using var cmd = new SqlCommand(sql, conn, tx);
        cmd.Parameters.Add("@p_take", SqlDbType.Int).Value = 50;
        cmd.Parameters.Add("@p_job_id", SqlDbType.BigInt).Value = jobId is { } id ? id : DBNull.Value;
        cmd.Parameters.Add("@p_include_children", SqlDbType.Bit).Value = includeChildren ? true : DBNull.Value;
        cmd.Parameters.Add("@p_namespace_name", SqlDbType.VarChar, 128).Value = namespaceName is null ? DBNull.Value : namespaceName;
        cmd.Parameters.Add("@p_event_code", SqlDbType.TinyInt).Value = DBNull.Value;
        cmd.Parameters.Add("@p_entity_code", SqlDbType.TinyInt).Value = DBNull.Value;
        cmd.Parameters.Add("@p_entity_id", SqlDbType.BigInt).Value = DBNull.Value;
        cmd.Parameters.Add("@p_definition_id", SqlDbType.Int).Value = DBNull.Value;
        cmd.Parameters.Add("@p_tenant_id", SqlDbType.Int).Value = DBNull.Value;
        cmd.Parameters.Add("@p_tenant_name", SqlDbType.VarChar, 128).Value = DBNull.Value;
        cmd.Parameters.Add("@p_worker_id", SqlDbType.Int).Value = workerId is { } w ? w : DBNull.Value;
        cmd.Parameters.Add("@p_created_from_utc", SqlDbType.DateTime2, 3).Value = DBNull.Value;
        cmd.Parameters.Add("@p_created_to_utc", SqlDbType.DateTime2, 3).Value = DBNull.Value;
        cmd.Parameters.Add("@p_cursor_created_at_utc", SqlDbType.DateTime2, 3).Value = DBNull.Value;
        cmd.Parameters.Add("@p_cursor_id", SqlDbType.BigInt).Value = DBNull.Value;

        var plans = await ReadPlansAsync(cmd, ct);
        await tx.RollbackAsync(ct);
        return plans;
    }

    private static async Task<List<XDocument>> CapturePurgeEventsPlansAsync(
        SqlConnection conn,
        string sql,
        int namespaceId,
        CancellationToken ct
    )
    {
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        await using (var stat = new SqlCommand("SET STATISTICS XML ON", conn, tx))
        {
            await stat.ExecuteNonQueryAsync(ct);
        }

        await using var cmd = new SqlCommand(sql, conn, tx);
        cmd.Parameters.Add("@p_namespace_id", SqlDbType.Int).Value = namespaceId;
        cmd.Parameters.Add("@p_cutoff_utc", SqlDbType.DateTime2, 3).Value = new DateTime(2026, 1, 1, 0, 5, 0, DateTimeKind.Utc);
        cmd.Parameters.Add("@p_after_created_utc", SqlDbType.DateTime2, 3).Value = new DateTime(2025, 12, 31, 0, 0, 0, DateTimeKind.Utc);
        cmd.Parameters.Add("@p_after_event_id", SqlDbType.BigInt).Value = 0L;
        cmd.Parameters.Add("@p_protected_job_ids", SqlDbType.NVarChar, -1).Value = DBNull.Value;
        cmd.Parameters.Add("@p_batch_size", SqlDbType.Int).Value = 2000;

        var plans = await ReadPlansAsync(cmd, ct);
        await tx.RollbackAsync(ct);
        return plans;
    }

    private static async Task<List<XDocument>> ReadPlansAsync(SqlCommand cmd, CancellationToken ct)
    {
        var plans = new List<XDocument>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        do
        {
            var isShowplan = reader.FieldCount == 1 && reader.GetName(0).Contains("Showplan", StringComparison.Ordinal);
            while (await reader.ReadAsync(ct))
            {
                if (isShowplan)
                {
                    plans.Add(XDocument.Parse(reader.GetString(0)));
                }
            }
        } while (await reader.NextResultAsync(ct));
        return plans;
    }

    private static IEnumerable<XElement> EventsOperators(IEnumerable<XDocument> plans) =>
        plans
            .SelectMany(p => p.Descendants(Showplan + "RelOp"))
            .Where(op =>
                op.Elements(Showplan + "IndexScan")
                    .Concat(op.Elements(Showplan + "TableScan"))
                    .Elements(Showplan + "Object")
                    .Any(o => (string?)o.Attribute("Table") == "[events]")
            );

    private static bool HasEventsSeek(IEnumerable<XDocument> plans, string indexName) =>
        EventsOperators(plans)
            .Any(op =>
                ((string?)op.Attribute("PhysicalOp") ?? "").Contains("Seek", StringComparison.Ordinal)
                && op.Elements(Showplan + "IndexScan").Elements(Showplan + "Object").Any(o => (string?)o.Attribute("Index") == indexName)
            );

    private static void AssertHasEventsSeek(IReadOnlyList<XDocument> plans, string indexName) =>
        Assert.True(HasEventsSeek(plans, indexName), $"Expected an Index Seek on events.{indexName}:\n{FormatPlans(plans)}");

    private static void AssertNoEventsScan(IReadOnlyList<XDocument> plans)
    {
        var scans = EventsOperators(plans)
            .Where(op => ((string?)op.Attribute("PhysicalOp") ?? "").Contains("Scan", StringComparison.Ordinal))
            .ToList();
        Assert.True(scans.Count == 0, $"Unexpected scan on events:\n{FormatPlans(plans)}");
    }

    private static string FormatPlans(IEnumerable<XDocument> plans) => string.Join("\n---\n", plans.Select(p => p.ToString()));
}
