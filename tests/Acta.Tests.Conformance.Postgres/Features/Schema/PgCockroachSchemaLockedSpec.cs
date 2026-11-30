using Acta.Postgres;
using Acta.Tests.Conformance.Postgres.Testing;
using Acta.Tests.Conformance.Schema;
using Acta.Tests.Conformance.Testing;
using Npgsql;
using Xunit;

namespace Acta.Tests.Conformance.Postgres.Features.Schema;

/// <summary>
/// On CockroachDB, existing tables default to <c>schema_locked = true</c>, which blocks DDL inside an atomic
/// <c>autocommit_before_ddl = off</c> transaction with SQLSTATE <c>57000</c>. When migrations are pending over existing
/// Acta tables (an interrupted install or a later upgrade), <see cref="PostgresMigrations.ApplyAsync"/> unlocks them,
/// applies the migrations atomically, and restores <c>schema_locked = true</c> afterward.
/// </summary>
[Collection(SchemaDdlAlone.Name)]
public sealed class PgCockroachSchemaLockedSpec : IntegrationSpec<PgConformanceFixture>
{
    [Fact(DisplayName = "An interrupted CockroachDB install with schema_locked tables self-heals and restores schema_locked")]
    public async Task An_interrupted_install_with_schema_locked_tables_self_heals_and_restores_locks()
    {
        Assert.SkipWhen(IntegrationConfig.PostgresServer != PgServer.CockroachDb, "schema_locked = true is specific to CockroachDB.");
        var ct = TestContext.Current.CancellationToken;
        await using var probe = await Fixture.CreateHistoryProbeAsync(history: []);
        var schema = probe.SchemaName;

        var shipped = SchemaMigrations.Discover(typeof(PostgresMigrations).Assembly).Select(m => m.Name).ToList();
        var initial = await TestDdl.RunAsync(() => PostgresMigrations.ApplyAsync(probe.ConnectionString, schema, ct));
        Assert.Equal(shipped, initial);

        // Simulate an interrupted install: Acta tables exist with schema_locked = true, one index is missing,
        // and the migration history row was never recorded. CockroachDB requires each schema_locked toggle to
        // run as its own single-statement implicit transaction.
        await using var conn = new NpgsqlConnection(probe.ConnectionString);
        await conn.OpenAsync(ct);
        await TestDdl.RunAsync(async () =>
        {
            await PgConformanceFixture.RetryDdlAsync(() =>
                PgConformanceFixture.ExecuteDdlAsync(conn, $"ALTER TABLE {schema}.alerts SET (schema_locked = false);")
            );
            await PgConformanceFixture.RetryDdlAsync(() =>
                PgConformanceFixture.ExecuteDdlAsync(conn, $"DROP INDEX IF EXISTS {schema}.alerts@ix_alerts_job;")
            );
            await PgConformanceFixture.RetryDdlAsync(() =>
                PgConformanceFixture.ExecuteDdlAsync(conn, $"ALTER TABLE {schema}.alerts SET (schema_locked = true);")
            );
            await PgConformanceFixture.RetryDdlAsync(() => PgConformanceFixture.ExecuteDdlAsync(conn, $"DELETE FROM {schema}.migrations;"));
        });

        // Confirm the table is locked and the index is gone before re-applying.
        Assert.False(await IndexExistsAsync(conn, schema, "ix_alerts_job", ct));
        Assert.Contains("alerts", await CockroachSchemaLock.ListLockedTablesAsync(conn, schema, ["alerts"], ct));

        var healed = await TestDdl.RunAsync(() => PostgresMigrations.ApplyAsync(probe.ConnectionString, schema, ct));
        Assert.Equal(shipped, healed);

        // Missing index was recreated and schema_locked = true is restored on every Acta table.
        Assert.True(await IndexExistsAsync(conn, schema, "ix_alerts_job", ct));
        var unlocked = await CountUnlockedActaTablesAsync(conn, schema, ct);
        Assert.Equal(0, unlocked);

        // A steady-state apply sees nothing pending and runs no ALTER TABLE: an explicitly unlocked table stays unlocked.
        await TestDdl.RunAsync(() =>
            PgConformanceFixture.RetryDdlAsync(() =>
                PgConformanceFixture.ExecuteDdlAsync(conn, $"ALTER TABLE {schema}.tenants SET (schema_locked = false);")
            )
        );
        try
        {
            var steady = await TestDdl.RunAsync(() => PostgresMigrations.ApplyAsync(probe.ConnectionString, schema, ct));
            Assert.Empty(steady);
            Assert.Empty(await CockroachSchemaLock.ListLockedTablesAsync(conn, schema, ["tenants"], ct));
        }
        finally
        {
            await TestDdl.RunAsync(() =>
                PgConformanceFixture.RetryDdlAsync(() =>
                    PgConformanceFixture.ExecuteDdlAsync(conn, $"ALTER TABLE {schema}.tenants SET (schema_locked = true);")
                )
            );
        }
    }

    private static async Task<bool> IndexExistsAsync(NpgsqlConnection conn, string schema, string indexName, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT EXISTS (
                SELECT 1
                FROM pg_class c
                INNER JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = @p_schema AND c.relname = @p_index AND c.relkind = 'i'
            )
            """,
            conn
        );
        cmd.Parameters.AddWithValue("@p_schema", schema);
        cmd.Parameters.AddWithValue("@p_index", indexName);
        return (bool)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private static async Task<long> CountUnlockedActaTablesAsync(NpgsqlConnection conn, string schema, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT count(*)
            FROM pg_class c
            INNER JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE
                n.nspname = @p_schema
                AND c.relkind = 'r'
                AND NOT ('schema_locked=true' = ANY (COALESCE(c.reloptions, ARRAY[]::TEXT[])))
            """,
            conn
        );
        cmd.Parameters.AddWithValue("@p_schema", schema);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
    }
}
