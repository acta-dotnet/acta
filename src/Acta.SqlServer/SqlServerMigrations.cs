using Microsoft.Data.SqlClient;

namespace Acta.SqlServer;

/// <summary>The DDL a consumer applies on SQL Server: Acta's own migrations, and the outbox table a producer stages into.</summary>
public static class SqlServerMigrations
{
    /// <summary>
    /// Applies every Acta migration the database lacks into <paramref name="schema"/>, in one transaction under the schema
    /// lock, and returns their names in order; an empty list means the schema is up to date. The database must exist, and
    /// only it is opened, never master. The code form of the migrations <c>&lt;app&gt; jobs migrate</c> applies, for a
    /// separate tool; it deploys nothing, so the database gets its ledger row at its first deploy.
    /// </summary>
    public static Task<IReadOnlyList<string>> ApplyAsync(string connectionString, string schema = "acta", CancellationToken ct = default) =>
        SqlServerSchemaMigrator.ApplyToDatabaseAsync(connectionString, schema, new SqlProviderOptions().Advanced.DeadlockRetryAttempts, ct);

    /// <summary>
    /// Creates the outbox table in the producer's database when it is missing, or repairs missing outbox indexes and
    /// lock-escalation settings when incomplete, leaving existing rows intact, and returns whether it ran DDL; concurrent
    /// callers create it once. An unqualified table resolves through this login's default schema, so name the schema
    /// whenever the relay's login differs. It never changes the database's settings.
    /// </summary>
    public static async Task<bool> ApplyOutboxAsync(
        string connectionString,
        string table = "acta_outbox",
        string? schema = null,
        CancellationToken ct = default
    )
    {
        var script = CreateOutboxScript(table, schema);
        SqlServerSchemaMigrator.RequireDatabase(connectionString);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        return await SchemaMigrations.ApplyOutboxAsync(
            connection,
            SqlServerSchemaMigrator.DialectToken,
            SqlServerSchemaMigrator.ProviderAssembly,
            table,
            schema,
            script,
            InstallTransaction.Plain,
            ct
        );
    }

    /// <summary>
    /// The outbox table's existence-guarded CREATE script, for the producer's own migrations (EF Core
    /// <c>migrationBuilder.Sql(...)</c>, DbUp, Flyway, a DBA), safe to replay over an interrupted or existing install:
    /// keys, the three named claim indexes, the six named checks, and lock escalation off. <c>ApplyOutboxAsync</c> runs
    /// it for a producer with no migration tool. The names take the relay source's lowercase identifier rule; with no
    /// schema the login default applies.
    /// </summary>
    public static string CreateOutboxScript(string table = "acta_outbox", string? schema = null)
    {
        var t = OutboxIdentifier.Qualify(table, schema);
        // Constraint and index names derive from the (bare) table so a non-default table name yields
        // collision-free objects; the default table yields exactly the canonical names. input_format_id is
        // tinyint, so its 0-255 range is enforced by the column type (no explicit check needed). Lock escalation
        // stays off (docs/sql-internals.md, "Outbox lock").
        return $"""
            IF OBJECT_ID(N'{t}', N'U') IS NULL
            CREATE TABLE {t} (
                id bigint IDENTITY(1,1) NOT NULL,
                job_ref uniqueidentifier NOT NULL,
                namespace_name varchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
                job_name varchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
                input_format_id tinyint NOT NULL,
                input varbinary(max) NULL,
                idempotency_key nvarchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NULL,
                correlation_key nvarchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NULL,
                concurrency_key nvarchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NULL,
                lane_name varchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NULL,
                job_priority_code tinyint NULL,
                next_run_at_utc datetime2(3) NULL,
                delay_seconds int NULL,
                tenant_name varchar(128) COLLATE Latin1_General_100_BIN2_UTF8 NULL,
                meta nvarchar(max) NULL,
                failure_message nvarchar(512) NULL,
                created_at_utc datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),
                outbox_status_code tinyint NOT NULL DEFAULT 10,
                failure_count int NOT NULL DEFAULT 0,
                next_attempt_at_utc datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),
                claim_token uniqueidentifier NULL,
                claim_until_utc datetime2(3) NULL,
                CONSTRAINT pk_{table} PRIMARY KEY (id),
                CONSTRAINT uq_{table}_job_ref UNIQUE (job_ref),
                CONSTRAINT ck_{table}_payload_pair CHECK (
                    (input_format_id = 0 AND input IS NULL) OR (input_format_id <> 0 AND input IS NOT NULL)),
                CONSTRAINT ck_{table}_delay_nonneg CHECK (delay_seconds IS NULL OR delay_seconds >= 0),
                CONSTRAINT ck_{table}_failure_nonneg CHECK (failure_count >= 0),
                CONSTRAINT ck_{table}_schedule_exclusive CHECK (next_run_at_utc IS NULL OR delay_seconds IS NULL),
                CONSTRAINT ck_{table}_meta_json CHECK (meta IS NULL OR ISJSON(meta) = 1),
                CONSTRAINT ck_{table}_claim_pair CHECK (
                    (outbox_status_code = 20 AND claim_token IS NOT NULL AND claim_until_utc IS NOT NULL)
                    OR (outbox_status_code <> 20 AND claim_token IS NULL AND claim_until_utc IS NULL))
            );
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{t}', N'U') AND name = N'ix_{table}_due')
            CREATE INDEX ix_{table}_due ON {t}
                (outbox_status_code, next_attempt_at_utc, id);
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{t}', N'U') AND name = N'ix_{table}_claims')
            CREATE INDEX ix_{table}_claims ON {t} (outbox_status_code, claim_until_utc);
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{t}', N'U') AND name = N'ix_{table}_lane')
            CREATE INDEX ix_{table}_lane ON {t} (namespace_name, lane_name, id);
            IF EXISTS (SELECT 1 FROM sys.tables WHERE object_id = OBJECT_ID(N'{t}', N'U') AND lock_escalation_desc <> N'DISABLE')
            ALTER TABLE {t} SET (LOCK_ESCALATION = DISABLE);
            """;
    }
}
