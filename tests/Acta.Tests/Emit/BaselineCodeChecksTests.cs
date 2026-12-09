using System.Text.RegularExpressions;
using Acta.Tests.Conformance.Sql;
using Acta.Tests.Conformance.Testing;
using Xunit;

namespace Acta.Tests.Emit;

/// <summary>
/// Static DDL-content checks over each provider's whole migration chain: a must-appear check passes on the baseline, and
/// a must-never-appear check covers every later migration too. The default checks guard <c>[DbColumn(Default = ...)]</c>
/// metadata the emitter could otherwise drop without anyone reading the SQL noticing.
/// </summary>
public class BaselineCodeChecksTests
{
    private static string SqlServerBaseline => ProvisionScript("mssql");

    private static string PgBaseline => ProvisionScript("pg");

    private static string SqliteBaseline => ProvisionScript("sqlite");

    /// <summary>
    /// A provider's drift-checked provisioning script: every migration in apply order, rendered for the default schema.
    /// </summary>
    internal static string ProvisionScript(string token) =>
        File.ReadAllText(Path.Combine(IntegrationConfig.FindRepoRoot(), "docs", "reference", $"schema-{token}.sql"));

    [Fact]
    public void SqlServerBaseline_RendersUtcNowDefaultForAuditTimestamps()
    {
        var sql = SqlServerBaseline;
        Assert.Contains("created_at_utc datetime2(3) DEFAULT SYSUTCDATETIME() NOT NULL", sql);
        Assert.Contains("modified_at_utc datetime2(3) DEFAULT SYSUTCDATETIME() NOT NULL", sql);
    }

    [Fact]
    public void SqlServerBaseline_RendersZeroDefaultForConcurrencyToken()
    {
        Assert.Contains("version bigint DEFAULT 0 NOT NULL", SqlServerBaseline);
    }

    [Fact]
    public void PgBaseline_RendersUtcNowDefaultForAuditTimestamps()
    {
        var sql = PgBaseline;
        Assert.Contains("created_at_utc timestamptz DEFAULT now() NOT NULL", sql);
        Assert.Contains("modified_at_utc timestamptz DEFAULT now() NOT NULL", sql);
    }

    [Fact]
    public void PgBaseline_RendersZeroDefaultForConcurrencyToken()
    {
        Assert.Contains("version bigint DEFAULT 0 NOT NULL", PgBaseline);
    }

    [Fact]
    public void EveryBaseline_LeavesScheduleTimeZoneWithoutAServerDefault()
    {
        Assert.Contains("time_zone_id varchar(128) NOT NULL", SqlServerBaseline);
        Assert.Contains("time_zone_id varchar(128) NOT NULL", PgBaseline);
        Assert.Contains("time_zone_id text NOT NULL", SqliteBaseline);
        Assert.DoesNotContain("time_zone_id varchar(128) DEFAULT", SqlServerBaseline);
        Assert.DoesNotContain("time_zone_id varchar(128) DEFAULT", PgBaseline);
        Assert.DoesNotContain("time_zone_id text DEFAULT", SqliteBaseline);
    }

    [Fact]
    public void Locks_are_keyed_by_namespace_kind_key_and_slot_and_carry_a_hold_token()
    {
        // A lock's identity is columns, never a composed key a statement would build or parse, and every hold carries
        // its CAS token.
        foreach (var baseline in new[] { SqlServerBaseline, PgBaseline, SqliteBaseline })
        {
            var locksTable = baseline.Split("CREATE TABLE", StringSplitOptions.None).First(t => IsTable(t, "locks"));
            Assert.Contains("PRIMARY KEY (namespace_id, lock_kind_code, lock_key, slot)", locksTable, StringComparison.Ordinal);
            Assert.Contains("hold_token", locksTable, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PgBaseline_ClaimIndex_CarriesNoNullsClause()
    {
        // The claim orders by next_run_at_utc ASC with PostgreSQL's default NULLS LAST, which the
        // index must match key for key or every claim sorts its candidates instead of walking them.
        // The filter leaves NULL instants out, so a parked wait never sits in a claim's path.
        Assert.Contains(
            "CREATE INDEX IF NOT EXISTS ix_jobs_state_claim_ready ON acta.jobs_state (namespace_id, job_priority_code DESC, next_run_at_utc, job_id, job_status_code) WHERE job_status_code IN (10, 20) AND next_run_at_utc IS NOT NULL;",
            PgBaseline,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void NoBaseline_EmitsNullsFirst()
    {
        Assert.DoesNotContain("NULLS FIRST", PgBaseline, StringComparison.Ordinal);
        Assert.DoesNotContain("NULLS FIRST", SqlServerBaseline, StringComparison.Ordinal);
        Assert.DoesNotContain("NULLS FIRST", SqliteBaseline, StringComparison.Ordinal);
    }

    [Fact]
    public void PgBaseline_WritesEveryInt32AsInt4() =>
        Assert.DoesNotMatch(@"(?i)\b(integer|int)\b", SqlCommentPolicyAssert.MaskStringsAndComments(PgBaseline));

    [Fact]
    public void EventsKey_MatchesPerProviderClustering_AndSqliteKeepsTheRowid()
    {
        // PostgreSQL keys events by (namespace_id, created_at_utc, event_id) so per-namespace timelines and retention
        // sweeps seek pk_events directly without ix_events_namespace_created. SQL Server clusters by
        // (worker_id, namespace_id, created_at_utc, event_id) so concurrent workers append to disjoint clustered tails
        // and keeps ROW-compressed ix_events_namespace_created. Both server PKs
        // include created_at_utc for declarative time-range partitioning. SQLite keeps event_id as its AUTOINCREMENT
        // rowid key.
        var sqlServer = EventsTable(SqlServerBaseline);
        Assert.Contains("event_id bigint IDENTITY(1,1) NOT NULL", sqlServer, StringComparison.Ordinal);
        Assert.Contains("worker_id int DEFAULT 0 NOT NULL", sqlServer, StringComparison.Ordinal);
        Assert.Contains(
            "CONSTRAINT pk_events PRIMARY KEY (worker_id, namespace_id, created_at_utc, event_id) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON)",
            sqlServer,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "CREATE INDEX ix_events_namespace_created ON acta.events (namespace_id, created_at_utc DESC, event_id DESC) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON, DATA_COMPRESSION = ROW);",
            SqlServerBaseline,
            StringComparison.Ordinal
        );

        var pg = EventsTable(PgBaseline);
        Assert.Contains("event_id bigint GENERATED BY DEFAULT AS IDENTITY (CACHE 100) NOT NULL", pg, StringComparison.Ordinal);
        Assert.Contains("worker_id int4 DEFAULT 0 NOT NULL", pg, StringComparison.Ordinal);
        Assert.Contains("CONSTRAINT pk_events PRIMARY KEY (namespace_id, created_at_utc, event_id)", pg, StringComparison.Ordinal);
        Assert.DoesNotContain("ix_events_namespace_created", PgBaseline, StringComparison.Ordinal);

        var sqlite = EventsTable(SqliteBaseline);
        Assert.Contains("event_id integer PRIMARY KEY AUTOINCREMENT", sqlite, StringComparison.Ordinal);
        Assert.Contains("worker_id integer DEFAULT 0 NOT NULL", sqlite, StringComparison.Ordinal);
        Assert.DoesNotContain("pk_events", sqlite, StringComparison.Ordinal);
        Assert.Contains("ix_events_namespace_created", SqliteBaseline, StringComparison.Ordinal);
    }

    private static string EventsTable(string baseline) =>
        baseline.Split("CREATE TABLE", StringSplitOptions.None).First(t => IsTable(t, "events")).Split(");")[0];

    /// <summary>Whether a <c>CREATE TABLE</c> chunk creates <paramref name="table"/>: <c>acta.events</c>, or <c>main.acta_events</c> on SQLite.</summary>
    private static bool IsTable(string chunk, string table) => Regex.IsMatch(chunk.Split('\n')[0], $@"[._]{table} \(\s*$");

    [Fact]
    public void Baselines_cache_only_the_job_and_event_ids()
    {
        // Each draw from an uncached sequence is a write of its own on a distributed server; the catalog identities stay
        // uncached. SQL Server's identities reserve ids for the server, so only its job sequence names a cache, the block
        // every session shares, and SQLite has no clause.
        Assert.Equal(
            ["event_id", "job_id"],
            Regex.Matches(PgBaseline, @"(\w+) bigint GENERATED BY DEFAULT AS IDENTITY \(CACHE 100\)").Select(m => m.Groups[1].Value).Order()
        );
        Assert.Equal(2, Regex.Count(PgBaseline, @"\bCACHE\b"));
        Assert.Contains(
            "CREATE SEQUENCE acta.jobs_job_id_seq AS bigint START WITH 1 MINVALUE 1 MAXVALUE 99999999999999 CACHE 1000;",
            SqlServerBaseline,
            StringComparison.Ordinal
        );
        Assert.Equal(1, Regex.Count(SqlServerBaseline, @"\bCACHE\b"));
        Assert.DoesNotMatch(@"\bCACHE\b", SqliteBaseline);
    }

    [Fact]
    public void SqlServer_statements_draw_job_ids_as_the_column_default_draws()
    {
        // A statement that draws a job id before its insert spells out the column default's draw.
        static string Draw(string schema) => $"(@@SPID & 63) * CAST(100000000000000 AS bigint) + NEXT VALUE FOR {schema}.jobs_job_id_seq";
        Assert.Contains($"DEFAULT ({Draw("acta")})", SqlServerBaseline, StringComparison.Ordinal);

        var draws = 0;
        foreach (
            var (path, sql) in ProviderSqlResources
                .Enumerate("mssql")
                .Where(r => r.Sql.Contains("jobs_job_id_seq", StringComparison.Ordinal))
        )
        {
            var drawn = Regex.Count(sql, @"NEXT VALUE FOR \{\{schema\}\}\.jobs_job_id_seq");
            Assert.Equal((path, drawn), (path, Regex.Count(sql, Regex.Escape(Draw("{{schema}}")), RegexOptions.IgnoreCase)));
            draws += drawn;
        }
        Assert.True(draws > 0, "no statement draws a job id");
    }

    [Fact]
    public void Every_SqlServer_key_takes_the_sequential_key_option()
    {
        var keys = Regex
            .Matches(SqlServerBaseline, @"CONSTRAINT pk_\w+ PRIMARY KEY [^\n]*|CREATE (?:UNIQUE )?INDEX \w+ ON acta\.[^\n]*")
            .Select(m => m.Value)
            .ToList();
        Assert.True(keys.Count > 20, $"only {keys.Count} SQL Server keys found; the scan is broken.");
        Assert.All(keys, key => Assert.Contains("OPTIMIZE_FOR_SEQUENTIAL_KEY = ON", key, StringComparison.Ordinal));
        Assert.DoesNotContain("OPTIMIZE_FOR_SEQUENTIAL_KEY", PgBaseline, StringComparison.Ordinal);
        Assert.DoesNotContain("OPTIMIZE_FOR_SEQUENTIAL_KEY", SqliteBaseline, StringComparison.Ordinal);
    }

    [Fact]
    public void Events_keep_namespace_timeline_and_partial_alertable_indexes()
    {
        // A first attempt's success enters no alertable index. PostgreSQL and SQLite filter with an OR; SQL Server, whose
        // filtered indexes take none, splits the set in two.
        foreach (var baseline in new[] { SqlServerBaseline, PgBaseline, SqliteBaseline })
        {
            Assert.Contains("ix_events_namespace_timeline", baseline, StringComparison.Ordinal);
        }
        foreach (var baseline in new[] { PgBaseline, SqliteBaseline })
        {
            Assert.Contains(
                "WHERE entity_code = 4 AND (event_code IN (9, 10, 13) OR (event_code = 11 AND execution_number > 1))",
                baseline,
                StringComparison.Ordinal
            );
            Assert.DoesNotContain("ix_events_alertable_failures", baseline, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("ix_events_alertable ", SqlServerBaseline, StringComparison.Ordinal);

        Assert.Contains(
            "CREATE INDEX ix_events_alertable_failures ON acta.events (namespace_id, created_at_utc, execution_number, event_id) WHERE entity_code = 4 AND event_code IN (9, 10, 13) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON, DATA_COMPRESSION = ROW);",
            SqlServerBaseline,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "CREATE INDEX ix_events_alertable_successes ON acta.events (namespace_id, created_at_utc, execution_number, event_id) WHERE entity_code = 4 AND event_code = 11 AND execution_number > 1 WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON, DATA_COMPRESSION = ROW);",
            SqlServerBaseline,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "CREATE INDEX ix_events_namespace_timeline ON acta.events (namespace_id, event_code, created_at_utc, event_id) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON, DATA_COMPRESSION = ROW);",
            SqlServerBaseline,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "CREATE INDEX ix_events_duration ON acta.events (namespace_id, definition_id, created_at_utc) INCLUDE (event_code, duration_ms, wait_ms) WHERE event_code IN (9, 11, 13) AND duration_ms IS NOT NULL WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON, DATA_COMPRESSION = ROW);",
            SqlServerBaseline,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "CREATE INDEX ix_events_lineage_timeline ON acta.events (lineage_root_job_id, created_at_utc, event_id) WHERE lineage_root_job_id IS NOT NULL WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON, DATA_COMPRESSION = ROW);",
            SqlServerBaseline,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "CREATE INDEX ix_events_entity_timeline ON acta.events (entity_code, entity_id, created_at_utc, event_id) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON, DATA_COMPRESSION = ROW);",
            SqlServerBaseline,
            StringComparison.Ordinal
        );
        Assert.Contains("ALTER TABLE acta.events SET (LOCK_ESCALATION = DISABLE);", SqlServerBaseline, StringComparison.Ordinal);
    }

    [Fact]
    public void SqlServerBaseline_TypesManifestAsNvarcharMax()
    {
        Assert.Contains("manifest nvarchar(max) NOT NULL,", SqlServerBaseline, StringComparison.Ordinal);
        Assert.Contains("manifest                             NVARCHAR(MAX) NOT NULL,", SqlServerBaseline, StringComparison.Ordinal);
    }

    [Fact]
    public void PgBaseline_KeepsInitFreeOfNativeReloptions_AndMigratorAppliesThemOnlyOnNativePostgres()
    {
        // The shared PG init migration runs on PostgreSQL, CockroachDB, and YugabyteDB alike, so it stays free of
        // PG-only reloptions and DO blocks; PostgresSchemaMigrator applies them after detecting native PostgreSQL,
        // and the DBA provisioning script (schema-pg.sql) guards them behind a version() check with dynamic EXECUTE.
        // CockroachDB's script leaves both native blocks out.
        var pgInitFile = Assert.Single(
            Directory.GetFiles(Path.Combine(IntegrationConfig.FindRepoRoot(), "src", "Acta.Postgres", "Migrations"), "M*_init.sql")
        );
        var pgInitSql = File.ReadAllText(pgInitFile);
        Assert.DoesNotContain("autovacuum_vacuum_scale_factor", pgInitSql, StringComparison.Ordinal);
        Assert.DoesNotContain("DO $$", pgInitSql, StringComparison.Ordinal);
        var cockroachScript = ProvisionScript("cockroach");
        Assert.DoesNotContain("plan_cache_mode", cockroachScript, StringComparison.Ordinal);
        Assert.DoesNotContain("reloptions", cockroachScript, StringComparison.Ordinal);
        Assert.Contains(
            InstallSql.PostgresRoutineSettings("acta").ReplaceLineEndings("\n"),
            PgBaseline.ReplaceLineEndings("\n"),
            StringComparison.Ordinal
        );
        Assert.DoesNotContain("autovacuum_vacuum_scale_factor", SqlServerBaseline, StringComparison.Ordinal);
        Assert.DoesNotContain("autovacuum_vacuum_scale_factor", SqliteBaseline, StringComparison.Ordinal);

        var nativeSql = Acta.Postgres.PostgresSchemaMigrator.BuildNativeStorageParametersSql("acta");
        Assert.NotNull(nativeSql);
        Assert.Contains(
            "ALTER TABLE acta.jobs_state SET (autovacuum_vacuum_scale_factor = 0.02, autovacuum_vacuum_cost_limit = 2000);",
            nativeSql,
            StringComparison.Ordinal
        );
        Assert.DoesNotContain("ALTER TABLE acta.jobs_state SET (fillfactor", nativeSql, StringComparison.Ordinal);

        foreach (var table in new[] { "lanes", "locks", "steps", "checkpoints", "schedules_state", "workers" })
        {
            Assert.Contains(
                $"ALTER TABLE acta.{table} SET (fillfactor = 80, autovacuum_vacuum_scale_factor = 0.02, autovacuum_vacuum_cost_limit = 2000);",
                nativeSql,
                StringComparison.Ordinal
            );
        }

        // Already-tuned schemas produce null (zero ALTER TABLE locks); a single missing table emits only that table.
        var allTuned = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            ["jobs_state"] = ["autovacuum_vacuum_scale_factor=0.02", "autovacuum_vacuum_cost_limit=2000"],
        };
        foreach (var table in new[] { "lanes", "locks", "steps", "checkpoints", "schedules_state", "workers" })
        {
            allTuned[table] = ["fillfactor=80", "autovacuum_vacuum_scale_factor=0.02", "autovacuum_vacuum_cost_limit=2000"];
        }
        Assert.Null(Acta.Postgres.PostgresSchemaMigrator.BuildNativeStorageParametersSql("acta", allTuned));

        allTuned["locks"].Remove("fillfactor=80");
        var healSql = Acta.Postgres.PostgresSchemaMigrator.BuildNativeStorageParametersSql("acta", allTuned);
        Assert.Equal("ALTER TABLE acta.locks SET (fillfactor = 80);", healSql?.Trim());

        // Tables absent from pg_class (relkind = 'r') — e.g., DBA-partitioned parents (relkind = 'p') — are skipped.
        var withoutPartitioned = new Dictionary<string, HashSet<string>>(allTuned, StringComparer.Ordinal);
        withoutPartitioned["locks"] = ["fillfactor=80", "autovacuum_vacuum_scale_factor=0.02", "autovacuum_vacuum_cost_limit=2000"];
        withoutPartitioned.Remove("jobs_state");
        Assert.Null(Acta.Postgres.PostgresSchemaMigrator.BuildNativeStorageParametersSql("acta", withoutPartitioned));

        // The DBA provisioning script inspects pg_class.reloptions (relkind = 'r') and sets only missing keys.
        var provisionBlock = Acta.Emit.Features.Docs.ProvisionScriptEmitter.NativePgStorageParametersBlock("acta");
        Assert.NotNull(provisionBlock);
        Assert.Contains("IF version() NOT LIKE '%-YB-%' THEN", provisionBlock, StringComparison.Ordinal);
        Assert.Contains("c.relkind = 'r'", provisionBlock, StringComparison.Ordinal);
        Assert.Contains("c.reloptions", provisionBlock, StringComparison.Ordinal);
        Assert.Contains(
            "('jobs_state', ARRAY['autovacuum_vacuum_scale_factor = 0.02', 'autovacuum_vacuum_cost_limit = 2000'])",
            provisionBlock,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "('locks', ARRAY['fillfactor = 80', 'autovacuum_vacuum_scale_factor = 0.02', 'autovacuum_vacuum_cost_limit = 2000'])",
            provisionBlock,
            StringComparison.Ordinal
        );
        Assert.Contains("EXECUTE format('ALTER TABLE %I.%I SET (%s)'", provisionBlock, StringComparison.Ordinal);
    }

    [Fact]
    public void PgMigrator_PreservesIntentionalDbaReloptionOverrides_AndSetsOnlyMissingKeys()
    {
        var current = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            ["jobs_state"] = ["autovacuum_vacuum_scale_factor=0.05", "autovacuum_vacuum_cost_limit=4000"],
            ["lanes"] = ["fillfactor=70", "autovacuum_vacuum_scale_factor=0.01", "autovacuum_vacuum_cost_limit=3000"],
            ["locks"] = ["fillfactor=70", "toast_tuple_target=128"],
            ["steps"] = ["FILLFACTOR = 65", "autovacuum_vacuum_scale_factor=0.03"],
            ["checkpoints"] = ["fillfactor=90", "autovacuum_vacuum_scale_factor=0.02", "autovacuum_vacuum_cost_limit=2000"],
            ["schedules_state"] = ["fillfactor=75", "autovacuum_vacuum_scale_factor=0.02", "autovacuum_vacuum_cost_limit=2000"],
            ["workers"] = ["fillfactor=85", "autovacuum_vacuum_scale_factor=0.04", "autovacuum_vacuum_cost_limit=1500"],
        };

        // Fully overridden tables (jobs_state, lanes, checkpoints, schedules_state, workers) emit nothing;
        // partially overridden tables (locks, steps) emit ONLY the missing keys without overwriting custom values.
        var sql = Acta.Postgres.PostgresSchemaMigrator.BuildNativeStorageParametersSql("acta", current);
        Assert.NotNull(sql);
        Assert.DoesNotContain("acta.jobs_state", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("acta.lanes", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("acta.checkpoints", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("acta.schedules_state", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("acta.workers", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("fillfactor", sql, StringComparison.OrdinalIgnoreCase);

        Assert.Contains(
            "ALTER TABLE acta.locks SET (autovacuum_vacuum_scale_factor = 0.02, autovacuum_vacuum_cost_limit = 2000);",
            sql,
            StringComparison.Ordinal
        );
        Assert.Contains("ALTER TABLE acta.steps SET (autovacuum_vacuum_cost_limit = 2000);", sql, StringComparison.Ordinal);

        // Once the missing keys are set with custom DBA values too, re-running produces null (zero ALTER TABLE locks).
        current["locks"].Add("autovacuum_vacuum_scale_factor=0.01");
        current["locks"].Add("autovacuum_vacuum_cost_limit=1000");
        current["steps"].Add("autovacuum_vacuum_cost_limit=1000");
        Assert.Null(Acta.Postgres.PostgresSchemaMigrator.BuildNativeStorageParametersSql("acta", current));
    }
}
