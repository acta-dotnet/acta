using Npgsql;

namespace Acta.Postgres;

/// <summary>The DDL a consumer applies on PostgreSQL: Acta's own migrations, and the outbox table a producer stages into.</summary>
public static class PostgresMigrations
{
    private const int MaxTableLength = 63 - 22;

    /// <summary>
    /// Applies every Acta migration the database lacks into <paramref name="schema"/>, in one transaction under the schema
    /// lock, and returns their names in order; an empty list means the schema is up to date. The database must exist, and
    /// only it is opened. The code form of the migrations <c>&lt;app&gt; jobs migrate</c> applies, for a separate tool; it
    /// deploys nothing, so the database gets its ledger row at its first deploy.
    /// </summary>
    public static Task<IReadOnlyList<string>> ApplyAsync(
        string connectionString,
        string schema = "acta",
        CancellationToken cancellationToken = default
    ) =>
        PostgresSchemaMigrator.ApplyToDatabaseAsync(
            connectionString,
            schema,
            new SqlProviderOptions().DeadlockRetryAttempts,
            cancellationToken
        );

    /// <summary>
    /// Creates the outbox table in the producer's database when it is missing, or repairs missing outbox indexes when
    /// incomplete, leaving existing rows intact, and returns whether it ran DDL; concurrent callers create it once. An
    /// unqualified table resolves through this login's <c>search_path</c>, so name the schema whenever the relay's login
    /// differs.
    /// </summary>
    public static async Task<bool> ApplyOutboxAsync(
        string connectionString,
        string table = "acta_outbox",
        string? schema = null,
        CancellationToken cancellationToken = default
    )
    {
        var script = CreateOutboxScript(table, schema);
        PostgresSchemaMigrator.RequireDatabase(connectionString);
        var hosts = YugabyteCatalogConvergence.ParseMultiHostEndpoints(connectionString);
        var server = PostgresServer.PostgreSql;
        long? targetCatalogVersion = null;
        var convergeSchema = schema;
        var retryAttempts = new SqlProviderOptions().DeadlockRetryAttempts;
        var dialect = new PostgresDialect();

        var applied = await DeadlockRetry.RunAsync(
            async token =>
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync(token);
                server = await PostgresSchemaMigrator.DetectServerAsync(connection, token);
                var (effectiveSchema, effectiveScript, alreadyComplete) = await ResolveEffectiveOutboxAsync(
                    connection,
                    table,
                    schema,
                    script,
                    token
                );
                if (alreadyComplete)
                {
                    convergeSchema = effectiveSchema;
                    if (server == PostgresServer.YugabyteDb && hosts.Length > 1)
                    {
                        targetCatalogVersion = await YugabyteCatalogConvergence.ReadCatalogVersionWithRetryAsync(
                            connection,
                            retryAttempts,
                            token
                        );
                    }

                    return false;
                }

                var install = PostgresSchemaMigrator.CreateInstallTransaction(connection, server);
                Func<System.Data.Common.DbTransaction, CancellationToken, Task>? afterLockAsync =
                    server == PostgresServer.YugabyteDb && hosts.Length > 1
                        ? (tx, ct) => YugabyteCatalogConvergence.WaitForLocalCatalogAsync(connection, tx, ct)
                        : null;

                Task<bool> ApplyAsync() =>
                    SchemaMigrations.ApplyOutboxAsync(
                        connection,
                        PostgresSchemaMigrator.DialectToken,
                        table,
                        effectiveSchema,
                        effectiveScript,
                        install,
                        token,
                        afterLockAsync,
                        isTransientPostCommitRead: dialect.IsTransientConflict
                    );

                var created =
                    server == PostgresServer.CockroachDb
                        ? await CockroachSchemaLock.RunWithUnlockedOutboxTableAsync(
                            connectionString,
                            connection,
                            table,
                            effectiveSchema,
                            retryAttempts,
                            ApplyAsync,
                            token
                        )
                        : await ApplyAsync();

                convergeSchema = effectiveSchema;
                if (server == PostgresServer.YugabyteDb && hosts.Length > 1)
                {
                    if (convergeSchema is null)
                    {
                        try
                        {
                            var resolved = await PostgresSchemaMigrator.ResolveTableSchemaAsync(connection, table, token);
                            if (resolved is not null && SqlIdentifierSyntax.IsBareIdentifier(resolved))
                            {
                                convergeSchema = resolved;
                            }
                        }
                        catch (PostgresException ex) when (dialect.IsTransientConflict(ex)) { }
                    }

                    targetCatalogVersion = await YugabyteCatalogConvergence.ReadCatalogVersionWithRetryAsync(
                        connection,
                        retryAttempts,
                        token
                    );
                }

                return created;
            },
            ex =>
                dialect.IsTransientConflict(ex) || (server == PostgresServer.CockroachDb && CockroachSchemaLock.IsSchemaLockedConflict(ex)),
            retryAttempts,
            cancellationToken
        );

        if (server == PostgresServer.YugabyteDb && hosts.Length > 1)
        {
            var tableRef = OutboxIdentifier.Qualify(table, convergeSchema);
            var catalog = new SqlResourceCatalog(PostgresSchemaMigrator.DialectToken, convergeSchema, table);
            await YugabyteCatalogConvergence.WaitForClusterAsync(
                connectionString,
                hosts,
                targetCatalogVersion,
                async (peerConn, commandTimeoutSeconds, token) =>
                    (
                        await new SchemaOperations(peerConn, catalog, commandTimeoutSeconds).GetOutboxTableAsync(transaction: null, token)
                    ).IsComplete,
                $"outbox table '{tableRef}'",
                cancellationToken
            );
        }

        return applied;
    }

    private static async Task<(string? EffectiveSchema, string EffectiveScript, bool AlreadyComplete)> ResolveEffectiveOutboxAsync(
        NpgsqlConnection conn,
        string table,
        string? schema,
        string script,
        CancellationToken ct
    )
    {
        if (schema is not null)
        {
            return (schema, script, AlreadyComplete: false);
        }

        // Pin an unqualified repair to the existing table's physical schema so search_path cannot create a shadow table.
        var existingSchema = await PostgresSchemaMigrator.ResolveTableSchemaAsync(conn, table, ct);
        if (existingSchema is null)
        {
            return (null, script, AlreadyComplete: false);
        }

        if (!SqlIdentifierSyntax.IsBareIdentifier(existingSchema))
        {
            // An already-complete outbox in a custom search_path schema needs no DDL; only refuse when repair would run.
            var probe = new SchemaOperations(
                conn,
                new SqlResourceCatalog(PostgresSchemaMigrator.DialectToken, schema: null, table),
                SchemaMigrations.CommandTimeoutSeconds
            );
            if ((await probe.GetOutboxTableAsync(transaction: null, ct)).IsComplete)
            {
                return (null, script, AlreadyComplete: true);
            }

            throw new InvalidOperationException(
                $"The unqualified outbox table '{table}' resolved through search_path to schema '{existingSchema}', "
                    + "which does not match Acta's lowercase bare-identifier rule; move the outbox table to a lowercase bare-identifier schema."
            );
        }

        return (existingSchema, CreateOutboxScript(table, existingSchema), AlreadyComplete: false);
    }

    /// <summary>
    /// The outbox table's existence-guarded CREATE script, for the producer's own migrations (EF Core
    /// <c>migrationBuilder.Sql(...)</c>, DbUp, Flyway, a DBA), safe to replay over an interrupted or existing install:
    /// keys, the three named claim indexes, and the named checks. <c>ApplyOutboxAsync</c> runs it for a producer with no
    /// migration tool. The names take the relay source's lowercase identifier rule; with no schema the database default
    /// applies.
    /// </summary>
    public static string CreateOutboxScript(string table = "acta_outbox", string? schema = null)
    {
        ArgumentNullException.ThrowIfNull(table);
        var t = OutboxIdentifier.Qualify(table, schema);
        // PostgreSQL truncates a name past 63 bytes, and the longest name derived below adds 22 to the
        // table's, so a longer table name would give several objects one truncated name.
        if (table.Length > MaxTableLength)
        {
            throw new ArgumentException(
                $"A PostgreSQL outbox table name may be at most {MaxTableLength} characters, so the constraint and index names derived from it stay within 63 bytes; '{table}' has {table.Length}.",
                nameof(table)
            );
        }
        // Constraint and index names derive from the (bare) table so a non-default table name yields
        // collision-free objects; the default table yields exactly the canonical names. timestamptz spans more years
        // than DateTime, so the run instant the claim reads into one is a check.
        return $"""
            CREATE TABLE IF NOT EXISTS {t} (
                id bigint GENERATED ALWAYS AS IDENTITY,
                job_ref uuid NOT NULL,
                namespace_name varchar(128) NOT NULL,
                job_name varchar(128) NOT NULL,
                input_format_id smallint NOT NULL,
                input bytea NULL,
                idempotency_key varchar(128) NULL,
                correlation_key varchar(64) NULL,
                concurrency_key varchar(128) NULL,
                lane_name varchar(128) NULL,
                job_priority_code smallint NULL,
                next_run_at_utc timestamptz NULL,
                delay_seconds int4 NULL,
                tenant_name varchar(128) NULL,
                meta jsonb NULL,
                failure_message varchar(512) NULL,
                created_at_utc timestamptz NOT NULL DEFAULT now(),
                outbox_status_code smallint NOT NULL DEFAULT 10,
                failure_count int4 NOT NULL DEFAULT 0,
                next_attempt_at_utc timestamptz NOT NULL DEFAULT now(),
                claim_token uuid NULL,
                claim_until_utc timestamptz NULL,
                CONSTRAINT pk_{table} PRIMARY KEY (id),
                CONSTRAINT uq_{table}_job_ref UNIQUE (job_ref),
                CONSTRAINT ck_{table}_payload_pair CHECK (
                    input_format_id BETWEEN 0 AND 255
                    AND ((input_format_id = 0 AND input IS NULL) OR (input_format_id <> 0 AND input IS NOT NULL))),
                CONSTRAINT ck_{table}_priority_range CHECK (job_priority_code IS NULL OR job_priority_code BETWEEN 0 AND 255),
                CONSTRAINT ck_{table}_delay_nonneg CHECK (delay_seconds IS NULL OR delay_seconds >= 0),
                CONSTRAINT ck_{table}_failure_nonneg CHECK (failure_count >= 0),
                CONSTRAINT ck_{table}_next_run_instant CHECK (
                    next_run_at_utc IS NULL
                    OR next_run_at_utc BETWEEN '0001-01-01 00:00:00+00' AND '9999-12-31 23:59:59.999999+00'),
                CONSTRAINT ck_{table}_schedule_exclusive CHECK (next_run_at_utc IS NULL OR delay_seconds IS NULL),
                CONSTRAINT ck_{table}_meta_json CHECK (meta IS NULL OR jsonb_typeof(meta) IS NOT NULL),
                CONSTRAINT ck_{table}_claim_pair CHECK (
                    (outbox_status_code = 20 AND claim_token IS NOT NULL AND claim_until_utc IS NOT NULL)
                    OR (outbox_status_code <> 20 AND claim_token IS NULL AND claim_until_utc IS NULL))
            );
            CREATE INDEX IF NOT EXISTS ix_{table}_due ON {t}
                (outbox_status_code, next_attempt_at_utc, id);
            CREATE INDEX IF NOT EXISTS ix_{table}_claims ON {t} (outbox_status_code, claim_until_utc);
            CREATE INDEX IF NOT EXISTS ix_{table}_lane ON {t} (namespace_name, lane_name, id);
            """;
    }
}
