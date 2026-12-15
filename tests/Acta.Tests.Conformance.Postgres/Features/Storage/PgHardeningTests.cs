using System.Text.RegularExpressions;
using Acta.Postgres;
using Acta.Tests.Conformance.Postgres.Testing;
using Acta.Tests.Conformance.Schema;
using Acta.Tests.Conformance.Sql;
using Acta.Tests.Conformance.Testing;
using Npgsql;
using Xunit;

namespace Acta.Tests.Conformance.Postgres.Features.Storage;

/// <summary>
/// Live native PostgreSQL verification for:
/// (1) <c>schema-pg.sql</c> preserving DBA reloption overrides and skipping partitioned parents (<c>relkind = 'p'</c>),
/// (2) <see cref="PostgresSchemaMigrator"/> skipping reloption tuning on no-op applies (preserving DBA <c>RESET</c> and
///     working under a non-owner role without <c>42501</c>) and skipping partitioned parents, and
/// (3) pooled <c>Max Auto Prepare=64</c> connections surviving a rolling <c>RETURNS TABLE</c> column addition via
///     <c>PostgresDialect.IsTransientConflict</c> retrying <c>0A000</c> (<c>RevalidateCachedQuery</c>).
/// </summary>
[Collection(SchemaDdlAlone.Name)]
public sealed partial class PgHardeningTests
{
    [Fact(
        DisplayName = "Provision script preserves DBA reloptions and skips partitioned parents; no-op migrate respects DBA RESET and non-owner role"
    )]
    public async Task Reloptions_respect_dba_overrides_reset_partitioned_tables_and_non_owner_noop_migrate()
    {
        var connString = IntegrationConfig.PostgresConnectionString;
        if (connString is null)
        {
            Assert.Skip("ACTA_TEST_PG is not set.");
        }
        Assert.SkipWhen(
            IntegrationConfig.PostgresServer != PgServer.PostgreSql,
            "Native PostgreSQL reloptions and partitioned-table checks require native PostgreSQL."
        );

        var ct = TestContext.Current.CancellationToken;
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var schema = $"acta_rel_{suffix}";
        var appRole = $"acta_nonowner_{suffix}";
        var appPassword = $"Pw_{suffix}_1!";
        var script = SchemaWord()
            .Replace(File.ReadAllText(Path.Combine(IntegrationConfig.FindRepoRoot(), "docs", "reference", "schema-pg.sql")), schema);

        await ActaSharedDatabase.EnsureReadyAsync(new PgConformanceFixture());

        await using var conn = new NpgsqlConnection(connString);
        await conn.OpenAsync(ct);

        try
        {
            // 1. Run schema-pg.sql verbatim on a fresh schema.
            await TestDdl.RunAsync(() => PgConformanceFixture.ExecuteDdlAsync(conn, script, ct));

            // Override fillfactor on locks to a custom DBA value (70), and reset autovacuum_vacuum_cost_limit on lanes.
            await TestDdl.RunAsync(() =>
                PgConformanceFixture.ExecuteDdlAsync(
                    conn,
                    $"ALTER TABLE {schema}.locks SET (fillfactor = 70); ALTER TABLE {schema}.lanes RESET (autovacuum_vacuum_cost_limit);",
                    ct
                )
            );

            // Re-run schema-pg.sql: must preserve fillfactor=70 on locks and heal only the missing key on lanes.
            await TestDdl.RunAsync(() => PgConformanceFixture.ExecuteDdlAsync(conn, script, ct));

            var locksOpts = await ReadRelOptionsAsync(conn, schema, "locks", ct);
            Assert.Contains("fillfactor=70", locksOpts);
            Assert.DoesNotContain("fillfactor=80", locksOpts);

            var lanesOpts = await ReadRelOptionsAsync(conn, schema, "lanes", ct);
            Assert.Contains("autovacuum_vacuum_cost_limit=2000", lanesOpts);

            // 2. Now DBA resets fillfactor on locks; a no-op PostgresSchemaMigrator.ApplyAsync (0 migrations applied)
            //    must NOT undo the DBA's RESET.
            await TestDdl.RunAsync(() => PgConformanceFixture.ExecuteDdlAsync(conn, $"ALTER TABLE {schema}.locks RESET (fillfactor);", ct));
            var appliedNoOp = await PostgresSchemaMigrator.ApplyToDatabaseAsync(connString, schema, retryAttempts: 3, ct: ct);
            Assert.Empty(appliedNoOp);

            var locksAfterNoOp = await ReadRelOptionsAsync(conn, schema, "locks", ct);
            Assert.DoesNotContain(locksAfterNoOp, opt => opt.StartsWith("fillfactor=", StringComparison.OrdinalIgnoreCase));

            // 3. A non-owner role with no ALTER TABLE privilege on hot tables succeeds on no-op ApplyToDatabaseAsync
            //    instead of failing 42501 on ALTER TABLE.
            await TestDdl.RunAsync(() =>
                PgConformanceFixture.ExecuteDdlAsync(
                    conn,
                    $"""
                    CREATE ROLE {appRole} LOGIN PASSWORD '{appPassword}';
                    GRANT USAGE, CREATE ON SCHEMA {schema} TO {appRole};
                    GRANT SELECT ON {schema}.migrations TO {appRole};
                    """,
                    ct
                )
            );

            var nonOwnerCsb = new NpgsqlConnectionStringBuilder(connString)
            {
                Username = appRole,
                Password = appPassword,
                Pooling = false,
            };
            // Prove the role truly cannot ALTER TABLE on the owner's locks table (42501), yet no-op apply succeeds.
            await using (var nonOwnerConn = new NpgsqlConnection(nonOwnerCsb.ConnectionString))
            {
                await nonOwnerConn.OpenAsync(ct);
                await using var alterCmd = nonOwnerConn.CreateCommand();
                alterCmd.CommandText = $"ALTER TABLE {schema}.locks SET (fillfactor = 80);";
                var denied = await Assert.ThrowsAsync<PostgresException>(() => alterCmd.ExecuteNonQueryAsync(ct));
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
            }
            var nonOwnerApplied = await PostgresSchemaMigrator.ApplyToDatabaseAsync(
                nonOwnerCsb.ConnectionString,
                schema,
                retryAttempts: 3,
                ct: ct
            );
            Assert.Empty(nonOwnerApplied);

            // 4. Replace locks with a declaratively partitioned table (relkind = 'p'): both the migrator's reloption
            //    pass and schema-pg.sql must skip it cleanly without throwing 42809.
            await TestDdl.RunAsync(() =>
                PgConformanceFixture.ExecuteDdlAsync(
                    conn,
                    $"""
                    DROP TABLE {schema}.locks;
                    CREATE TABLE {schema}.locks (
                        namespace_id INT4 NOT NULL,
                        lock_kind_code SMALLINT NOT NULL,
                        lock_key VARCHAR(128) NOT NULL,
                        slot BIGINT NOT NULL,
                        job_id BIGINT NULL,
                        expires_at_utc TIMESTAMPTZ NOT NULL,
                        hold_token UUID NOT NULL,
                        next_start_at_utc TIMESTAMPTZ NULL,
                        PRIMARY KEY (namespace_id, lock_kind_code, lock_key, slot)
                    ) PARTITION BY HASH (namespace_id);
                    """,
                    ct
                )
            );

            await PostgresSchemaMigrator.ApplyNativeStorageParametersAsync(conn, schema, ct);
            await TestDdl.RunAsync(() => PgConformanceFixture.ExecuteDdlAsync(conn, script, ct));
        }
        finally
        {
            await TestDdl.RunAsync(() =>
                PgConformanceFixture.RetryDdlAsync(async () =>
                {
                    await using var cleanup = new NpgsqlConnection(connString);
                    await cleanup.OpenAsync(CancellationToken.None);
                    await PgConformanceFixture.ExecuteDdlAsync(
                        cleanup,
                        $"DROP SCHEMA IF EXISTS {schema} CASCADE; DROP ROLE IF EXISTS {appRole};",
                        CancellationToken.None
                    );
                })
            );
        }
    }

    [Fact(DisplayName = "A login with no CREATE right on the database installs into a schema a DBA made, by jobs migrate and by script")]
    public async Task A_login_without_create_on_the_database_installs_into_an_existing_schema()
    {
        var connString = IntegrationConfig.PostgresConnectionString;
        if (connString is null)
        {
            Assert.Skip("ACTA_TEST_PG is not set.");
        }
        Assert.SkipWhen(
            IntegrationConfig.PostgresServer == PgServer.CockroachDb,
            "CockroachDB runs its own script, and its PUBLIC role may create a schema in every database by default."
        );

        var ct = TestContext.Current.CancellationToken;
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var migrated = $"acta_made_{suffix}";
        var scripted = $"acta_byhand_{suffix}";
        var login = $"acta_deploy_{suffix}";
        var password = $"Pw_{suffix}_1!";
        await ActaSharedDatabase.EnsureReadyAsync(new PgConformanceFixture());

        await using var dba = new NpgsqlConnection(connString);
        await dba.OpenAsync(ct);
        try
        {
            await TestDdl.RunAsync(() =>
                PgConformanceFixture.ExecuteDdlAsync(
                    dba,
                    $"""
                    CREATE ROLE {login} LOGIN PASSWORD '{password}';
                    CREATE SCHEMA {migrated};
                    CREATE SCHEMA {scripted};
                    GRANT USAGE, CREATE ON SCHEMA {migrated}, {scripted} TO {login};
                    """,
                    ct
                )
            );

            var deploy = new NpgsqlConnectionStringBuilder(connString)
            {
                Username = login,
                Password = password,
                Pooling = false,
            };
            await TestDdl.RunAsync(async () =>
                Assert.NotEmpty(
                    await PostgresSchemaMigrator.ApplyToDatabaseAsync(deploy.ConnectionString, migrated, retryAttempts: 3, ct: ct)
                )
            );

            var script = SchemaWord()
                .Replace(File.ReadAllText(Path.Combine(IntegrationConfig.FindRepoRoot(), "docs", "reference", "schema-pg.sql")), scripted);
            await using var conn = new NpgsqlConnection(deploy.ConnectionString);
            await conn.OpenAsync(ct);
            await TestDdl.RunAsync(() => PgConformanceFixture.ExecuteDdlAsync(conn, script, ct));
        }
        finally
        {
            await TestDdl.RunAsync(() =>
                PgConformanceFixture.RetryDdlAsync(async () =>
                {
                    await using var cleanup = new NpgsqlConnection(connString);
                    await cleanup.OpenAsync(CancellationToken.None);
                    await PgConformanceFixture.ExecuteDdlAsync(
                        cleanup,
                        $"DROP SCHEMA IF EXISTS {migrated} CASCADE; DROP SCHEMA IF EXISTS {scripted} CASCADE; DROP ROLE IF EXISTS {login};",
                        CancellationToken.None
                    );
                })
            );
        }
    }

    [Fact(DisplayName = "Pooled Max Auto Prepare=64 connection survives a RETURNS TABLE column addition via 0A000 retry")]
    public async Task Pooled_auto_prepare_survives_returns_table_column_addition()
    {
        var connString = IntegrationConfig.PostgresConnectionString;
        if (connString is null)
        {
            Assert.Skip("ACTA_TEST_PG is not set.");
        }
        Assert.SkipWhen(
            IntegrationConfig.PostgresServer != PgServer.PostgreSql,
            "Auto-prepare RevalidateCachedQuery (0A000) behavior is native PostgreSQL specific."
        );

        var ct = TestContext.Current.CancellationToken;
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var schema = $"acta_ap_{suffix}";

        await ActaSharedDatabase.EnsureReadyAsync(new PgConformanceFixture());

        await using var ddlConn = new NpgsqlConnection(connString);
        await ddlConn.OpenAsync(ct);

        // Pin MaxPoolSize = 1 so every DbSession call reuses the exact same physical connection whose _auto0 plan
        // becomes stale after DROP + CREATE widens the RETURNS TABLE column list.
        var pooledCsb = new NpgsqlConnectionStringBuilder(connString)
        {
            MaxPoolSize = 1,
            MinPoolSize = 1,
            MaxAutoPrepare = 64,
            AutoPrepareMinUsages = 2,
            ApplicationName = $"acta_ap_test_{suffix}",
        };

        var dialect = new PostgresDialect();
        await using var session = new DbSession(
            new SqlProviderOptions { ConnectionString = pooledCsb.ConnectionString, Schema = schema },
            dialect,
            new SqlResourceCatalog(typeof(PostgresDialect).Assembly, "pg", schema)
        );

        try
        {
            await TestDdl.RunAsync(() =>
                PgConformanceFixture.ExecuteDdlAsync(
                    ddlConn,
                    $"""
                    CREATE SCHEMA {schema};
                    CREATE OR REPLACE FUNCTION {schema}.probe_widen(p_id INT4)
                    RETURNS TABLE (id INT4, label TEXT)
                    LANGUAGE plpgsql
                    AS $$
                    BEGIN
                        RETURN QUERY SELECT p_id, 'v1'::TEXT;
                    END;
                    $$;
                    """,
                    ct
                )
            );

            // Warm up the single pooled connection past AutoPrepareMinUsages = 2 so SELECT * FROM probe_widen($1)
            // is server-prepared (_auto0) with 2 output columns.
            for (var i = 0; i < 4; i++)
            {
                var warmed = await session.RunWithRetryAsync(
                    async token =>
                    {
                        await using var c = await session.OpenConnectionAsync(token);
                        await using var cmd = c.CreateCommand();
                        cmd.Parameters.Add(dialect.CreateParameter(new DbParameterSpec("p_id", i, DbKind.Int32)));
                        dialect.ConfigureRoutineCommand(cmd, schema, "probe_widen");
                        await using var reader = await cmd.ExecuteReaderAsync(token);
                        Assert.True(await reader.ReadAsync(token));
                        return (reader.FieldCount, reader.GetInt32(0), reader.GetString(1));
                    },
                    ct
                );
                Assert.Equal((2, i, "v1"), warmed);
            }

            // Rolling migration widens RETURNS TABLE by dropping and recreating the function with a 3rd column.
            await TestDdl.RunAsync(() =>
                PgConformanceFixture.ExecuteDdlAsync(
                    ddlConn,
                    $"""
                    DROP FUNCTION {schema}.probe_widen(INT4);
                    CREATE FUNCTION {schema}.probe_widen(p_id INT4)
                    RETURNS TABLE (id INT4, label TEXT, extra TEXT)
                    LANGUAGE plpgsql
                    AS $$
                    BEGIN
                        RETURN QUERY SELECT p_id, 'v2'::TEXT, 'added'::TEXT;
                    END;
                    $$;
                    """,
                    ct
                )
            );

            // The first attempt on the warm pooled connection hits 0A000 (RevalidateCachedQuery), Npgsql evicts the
            // stale auto-prepared statement, and DbSession retries via PostgresDialect.IsTransientConflict -> succeeds!
            var attempts = 0;
            var widened = await session.RunWithRetryAsync(
                async token =>
                {
                    attempts++;
                    await using var c = await session.OpenConnectionAsync(token);
                    await using var cmd = c.CreateCommand();
                    cmd.Parameters.Add(dialect.CreateParameter(new DbParameterSpec("p_id", 42, DbKind.Int32)));
                    dialect.ConfigureRoutineCommand(cmd, schema, "probe_widen");
                    await using var reader = await cmd.ExecuteReaderAsync(token);
                    Assert.True(await reader.ReadAsync(token));
                    return (reader.FieldCount, reader.GetInt32(0), reader.GetString(1), reader.GetString(2));
                },
                ct
            );

            Assert.Equal(2, attempts);
            Assert.Equal((3, 42, "v2", "added"), widened);
        }
        finally
        {
            await TestDdl.RunAsync(() =>
                PgConformanceFixture.RetryDdlAsync(async () =>
                {
                    await using var cleanup = new NpgsqlConnection(connString);
                    await cleanup.OpenAsync(CancellationToken.None);
                    await PgConformanceFixture.ExecuteDdlAsync(cleanup, $"DROP SCHEMA IF EXISTS {schema} CASCADE;", CancellationToken.None);
                })
            );
        }
    }

    private static async Task<string[]> ReadRelOptionsAsync(NpgsqlConnection conn, string schema, string table, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT COALESCE(c.reloptions, ARRAY[]::TEXT[])
            FROM pg_catalog.pg_class c
            INNER JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = '{schema}' AND c.relname = '{table}' AND c.relkind = 'r';
            """;
        return (string[])(await cmd.ExecuteScalarAsync(ct))!;
    }

    [GeneratedRegex(@"\bacta\b")]
    private static partial Regex SchemaWord();
}
