using System.Text.RegularExpressions;
using Acta.Tests.Conformance.Postgres.Testing;
using Acta.Tests.Conformance.Schema;
using Acta.Tests.Conformance.Sql;
using Acta.Tests.Conformance.Testing;
using Npgsql;
using Xunit;

namespace Acta.Tests.Conformance.Postgres.Features.Schema;

/// <summary>
/// The published provisioning script (docs/reference/schema-pg.sql, schema-cockroach.sql on CockroachDB) must provision
/// a working schema when run verbatim, because DBA-run provisioning under an elevated principal is exactly how
/// locked-down deployments consume it. Runs the committed file against a fresh schema name (using
/// the header's own "replace the schema name throughout" instruction) and inspects the result.
/// </summary>
[Deploys("add-numbers")]
[Collection(SchemaDdlAlone.Name)]
public sealed partial class PgProvisionScriptSpec
{
    [Fact(DisplayName = "The published pg provision script provisions a fresh schema verbatim")]
    public async Task Published_script_provisions_a_fresh_schema()
    {
        var connString = IntegrationConfig.PostgresConnectionString;
        if (connString is null)
        {
            Assert.Skip("ACTA_TEST_PG is not set.");
        }
        var ct = TestContext.Current.CancellationToken;
        var schema = $"acta_provision_{Guid.NewGuid():N}"[..30];
        var published = PublishedScript();
        var script = SchemaWord().Replace(published, schema);

        // The shared bootstrap owns creating the test database; a clean CI runner has none until it
        // runs. Await it (the serialization point every fixture-based spec already passes through)
        // before opening the raw connection, so this spec never races or precedes that creation.
        await ActaSharedDatabase.EnsureReadyAsync(new PgConformanceFixture());

        await using var conn = new NpgsqlConnection(connString);
        await conn.OpenAsync(ct);
        try
        {
            await ProvisionAsync(connString, script, ct);

            // Seeded 'sys' occupies id 1 while the identity starts at 2, so the first user namespace takes id 2.
            // Deleting it returns MAX(namespace_id) to 1; Pass 2 must leave the sequence advanced past it.
            await using (var checkSys = conn.CreateCommand())
            {
                checkSys.CommandText = $"SELECT namespace_name FROM {schema}.namespaces WHERE namespace_id = 1";
                Assert.Equal("sys", (string?)await checkSys.ExecuteScalarAsync(ct));
            }

            int firstUserId;
            await using (var insertFirst = conn.CreateCommand())
            {
                insertFirst.CommandText =
                    $"INSERT INTO {schema}.namespaces (namespace_name, namespace_status_code) VALUES ('probe-a', 10) RETURNING namespace_id";
                firstUserId = Convert.ToInt32(await insertFirst.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
            }
            Assert.Equal(2, firstUserId);

            await using (var deleteFirst = conn.CreateCommand())
            {
                deleteFirst.CommandText = $"DELETE FROM {schema}.namespaces WHERE namespace_id = {firstUserId}";
                Assert.Equal(1, await deleteFirst.ExecuteNonQueryAsync(ct));
            }

            var sequenceBeforeRerun = await ReadNamespaceSequenceLastValueAsync(conn, schema, ct);

            // Second run verbatim: the header promises a re-run stamps nothing twice, preserves 'sys',
            // and never rewinds the namespaces identity sequence.
            await ProvisionAsync(connString, script, ct);

            var sequenceAfterRerun = await ReadNamespaceSequenceLastValueAsync(conn, schema, ct);
            Assert.True(
                sequenceAfterRerun >= sequenceBeforeRerun,
                $"expected persisted sequence last_value >= {sequenceBeforeRerun} after re-run, got {sequenceAfterRerun}"
            );

            // Insert on a fresh connection so per-session sequence caches (e.g. YugabyteDB's 100-value cache)
            // cannot mask a persisted sequence rewind.
            int secondUserId;
            await using (var fresh = new NpgsqlConnection(connString))
            {
                await fresh.OpenAsync(ct);
                await using var insertSecond = fresh.CreateCommand();
                insertSecond.CommandText =
                    $"INSERT INTO {schema}.namespaces (namespace_name, namespace_status_code) VALUES ('probe-b', 10) RETURNING namespace_id";
                secondUserId = Convert.ToInt32(
                    await insertSecond.ExecuteScalarAsync(ct),
                    System.Globalization.CultureInfo.InvariantCulture
                );
            }
            Assert.True(secondUserId > firstUserId, $"expected id > {firstUserId} after re-run, got {secondUserId}");

            // One history row per migration section in the file, no more (the double run must not
            // stamp anything twice), counted from the script's own BEGIN banners. Applied by hand, none
            // carries a content hash.
            var migrations = ProvisionScriptBanners.MigrationCount(published);
            Assert.True(migrations > 0, "the published script contains no migration banners");

            await using var probe = conn.CreateCommand();
            probe.CommandText =
                $"SELECT (SELECT COUNT(*) FROM {schema}.migrations), "
                + $"(SELECT COUNT(*) FROM {schema}.jobs), "
                + $"(SELECT COUNT(*) FROM information_schema.routines WHERE routine_schema = '{schema}'), "
                + $"(SELECT COUNT(*) FROM {schema}.migrations WHERE content_hash IS NULL), "
                + $"(SELECT COUNT(*) FROM {schema}.namespaces WHERE namespace_id = 1 AND namespace_name = 'sys')";
            await using var reader = await probe.ExecuteReaderAsync(ct);
            Assert.True(await reader.ReadAsync(ct));
            Assert.Equal(migrations, reader.GetInt64(0));
            Assert.Equal(0, reader.GetInt64(1));
            Assert.Equal(13, reader.GetInt64(2));
            Assert.Equal(migrations, reader.GetInt64(3));
            Assert.Equal(1, reader.GetInt64(4));
            await reader.CloseAsync();

            // On native PostgreSQL, the provisioning script applies all 7 hot-table reloptions verbatim.
            await using var versionCmd = conn.CreateCommand();
            versionCmd.CommandText = "SELECT version();";
            var version = Convert.ToString(await versionCmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture)
                ?? "";
            if (!version.StartsWith("CockroachDB", StringComparison.Ordinal) && !version.Contains("-YB-", StringComparison.Ordinal))
            {
                await using var relCmd = conn.CreateCommand();
                relCmd.CommandText =
                    $"SELECT COUNT(*) FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace "
                    + $"WHERE n.nspname = '{schema}' AND c.relkind = 'r' AND c.reloptions IS NOT NULL";
                Assert.Equal(7L, Convert.ToInt64(await relCmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture));
            }
        }
        finally
        {
            await CleanupAsync(connString, schema);
        }
    }

    [Fact(DisplayName = "A pg schema provisioned by the script runs with migrations disabled and keeps its data across a re-run")]
    public async Task Script_provisioned_schema_runs_and_keeps_its_data_across_a_rerun()
    {
        var connString = IntegrationConfig.PostgresConnectionString;
        if (connString is null)
        {
            Assert.Skip("ACTA_TEST_PG is not set.");
        }
        var ct = TestContext.Current.CancellationToken;
        var schema = $"acta_provision_{Guid.NewGuid():N}"[..30];
        var script = SchemaWord().Replace(PublishedScript(), schema);
        var fixture = new PgConformanceFixture();
        await ActaSharedDatabase.EnsureReadyAsync(fixture);

        try
        {
            await ProvisionAsync(connString, script, ct);
            var job = await ScriptProvisionedRuntime.RunJobAsync<PgProvisionScriptSpec>(fixture.ApplyProvider, schema, 2, 3, ct);
            await ProvisionAsync(connString, script, ct);
            await ScriptProvisionedRuntime.AssertSucceededAsync<PgProvisionScriptSpec>(fixture.ApplyProvider, schema, job, 5, ct);
        }
        finally
        {
            await CleanupAsync(connString, schema);
        }
    }

    [Fact(DisplayName = "The published pg provision script refuses a database a newer release already upgraded without replacing objects")]
    public async Task Published_script_refuses_a_newer_migration_without_replacing_objects()
    {
        var connString = IntegrationConfig.PostgresConnectionString;
        if (connString is null)
        {
            Assert.Skip("ACTA_TEST_PG is not set.");
        }
        var ct = TestContext.Current.CancellationToken;
        var schema = $"acta_provision_{Guid.NewGuid():N}"[..30];
        var script = SchemaWord().Replace(PublishedScript(), schema);
        const string Newer = "M99990101000000_newer";
        await ActaSharedDatabase.EnsureReadyAsync(new PgConformanceFixture());

        try
        {
            await ProvisionAsync(connString, script, ct);

            await using var conn = new NpgsqlConnection(connString);
            await conn.OpenAsync(ct);
            await using (var stamp = conn.CreateCommand())
            {
                stamp.CommandText = $"INSERT INTO {schema}.migrations (name, content_hash) VALUES ('{Newer}', NULL)";
                Assert.Equal(1, await stamp.ExecuteNonQueryAsync(ct));
            }

            var marked = ProviderSqlResources
                .Read("pg", "CompleteJobStep")
                .ReplaceLineEndings("\n")
                .Replace("{{schema}}", schema)
                .Replace("DECLARE\n", "DECLARE\n    v_newer_release_marker INT4 := 1;\n");
            await TestDdl.RunAsync(() => PgConformanceFixture.ExecuteDdlAsync(conn, marked, ct));
            Assert.Contains("v_newer_release_marker", await ReadCompleteJobStepBodyAsync(conn, schema, ct), StringComparison.Ordinal);

            var ex = await Assert.ThrowsAsync<PostgresException>(() => ProvisionAsync(connString, script, ct));
            Assert.Contains("A newer Acta release", ex.Message, StringComparison.Ordinal);

            Assert.Contains("v_newer_release_marker", await ReadCompleteJobStepBodyAsync(conn, schema, ct), StringComparison.Ordinal);
            await using var probe = conn.CreateCommand();
            probe.CommandText = $"SELECT COUNT(*) FROM {schema}.migrations WHERE name = '{Newer}'";
            Assert.Equal(1L, Convert.ToInt64(await probe.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture));
        }
        finally
        {
            await CleanupAsync(connString, schema);
        }
    }

    private static async Task<long> ReadNamespaceSequenceLastValueAsync(NpgsqlConnection conn, string schema, CancellationToken ct)
    {
        await using var seqCmd = conn.CreateCommand();
        seqCmd.CommandText = $"SELECT pg_get_serial_sequence('{schema}.namespaces', 'namespace_id')";
        var sequenceName = Convert.ToString(await seqCmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
        Assert.False(string.IsNullOrWhiteSpace(sequenceName));
        await using var valCmd = conn.CreateCommand();
        valCmd.CommandText = $"SELECT last_value FROM {sequenceName}";
        return Convert.ToInt64(await valCmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<string> ReadCompleteJobStepBodyAsync(NpgsqlConnection conn, string schema, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"SELECT p.prosrc FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace "
            + $"WHERE n.nspname = '{schema}' AND p.proname = 'complete_job_step'";
        return Assert.IsType<string>(await cmd.ExecuteScalarAsync(ct));
    }

    /// <summary>
    /// Runs <paramref name="sql"/> once verbatim behind the test DDL gate without retrying, so any single-pass
    /// failure surfaces directly as a DBA client would see it.
    /// </summary>
    private static Task ProvisionAsync(string connString, string sql, CancellationToken ct) =>
        TestDdl.RunAsync(async () =>
        {
            await using var conn = new NpgsqlConnection(connString);
            await conn.OpenAsync(ct);
            await PgConformanceFixture.ExecuteDdlAsync(conn, sql, ct);
        });

    private static Task CleanupAsync(string connString, string schema) =>
        TestDdl.RunAsync(() =>
            PgConformanceFixture.RetryDdlAsync(async () =>
            {
                await using var conn = new NpgsqlConnection(connString);
                await conn.OpenAsync(CancellationToken.None);
                await PgConformanceFixture.ExecuteDdlAsync(conn, $"DROP SCHEMA IF EXISTS {schema} CASCADE;", CancellationToken.None);
            })
        );

    // CockroachDB runs its own copy, without the native PostgreSQL section.
    private static string PublishedScript() =>
        File.ReadAllText(
            Path.Combine(
                IntegrationConfig.FindRepoRoot(),
                "docs",
                "reference",
                IntegrationConfig.PostgresServer == PgServer.CockroachDb ? "schema-cockroach.sql" : "schema-pg.sql"
            )
        );

    // The whole-word lowercase schema name, exactly what the script header tells a DBA to replace.
    [GeneratedRegex(@"\bacta\b")]
    private static partial Regex SchemaWord();
}
