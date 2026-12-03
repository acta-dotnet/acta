using Acta.Tests.Conformance.Testing;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Acta.Tests.Conformance.Sqlite.Features.Schema;

/// <summary>
/// The published provisioning script (docs/reference/schema-sqlite.sql) must provision a working
/// database when run verbatim, mirroring the pg/mssql provision-script specs so all three published
/// files are execution-proven. The script prefixes every name with the default schema, <c>acta</c>, in
/// <c>main</c>, so a fresh in-memory database stands in for the fresh schema.
/// </summary>
[Deploys("add-numbers")]
public sealed class SqliteProvisionScriptSpec
{
    [Fact(DisplayName = "The published sqlite provision script provisions a fresh database verbatim")]
    public async Task Published_script_provisions_a_fresh_database()
    {
        var ct = TestContext.Current.CancellationToken;
        var script = File.ReadAllText(Path.Combine(IntegrationConfig.FindRepoRoot(), "docs", "reference", "schema-sqlite.sql"));

        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync(ct);
        // Twice on purpose: the header promises that a re-run on a database the script provisioned
        // applies no migration twice, and the migration-row count below is what proves it.
        for (var pass = 0; pass < 2; pass++)
        {
            await using var provision = conn.CreateCommand();
            provision.CommandText = script;
            await ExecuteToEndAsync(provision, ct);
        }

        // One history row per migration section in the file, no more (the double run must not stamp
        // anything twice), counted from the script's own BEGIN banners. Applied by hand, none carries a
        // content hash.
        var migrations = ProvisionScriptBanners.MigrationCount(script);
        Assert.True(migrations > 0, "the published script contains no migration banners");

        await using var probe = conn.CreateCommand();
        probe.CommandText =
            "SELECT (SELECT COUNT(*) FROM main.acta_migrations), (SELECT COUNT(*) FROM main.acta_jobs), "
            + "(SELECT COUNT(*) FROM main.acta_migrations WHERE content_hash IS NULL)";
        await using var reader = await probe.ExecuteReaderAsync(ct);
        Assert.True(await reader.ReadAsync(ct));
        Assert.Equal(migrations, reader.GetInt64(0));
        Assert.Equal(0, reader.GetInt64(1));
        Assert.Equal(migrations, reader.GetInt64(2));
    }

    [Fact(DisplayName = "A sqlite database provisioned by the script runs with migrations disabled and keeps its data across a re-run")]
    public async Task Script_provisioned_database_runs_and_keeps_its_data_across_a_rerun()
    {
        var ct = TestContext.Current.CancellationToken;
        var script = File.ReadAllText(Path.Combine(IntegrationConfig.FindRepoRoot(), "docs", "reference", "schema-sqlite.sql"));
        // A file rather than :memory:, because the script, the host, and the re-run each open their own
        // connection and must all meet the same database.
        var path = Path.Combine(Path.GetTempPath(), $"acta-provision-{Guid.NewGuid():N}.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ConnectionString;
        void ApplyProvider(IActaBuilder builder, string schema) =>
            builder.UseSqlite(o =>
            {
                o.ConnectionString = connectionString;
                o.Schema = schema;
            });

        try
        {
            await RunScriptAsync(connectionString, script, ct);
            var job = await ScriptProvisionedRuntime.RunJobAsync<SqliteProvisionScriptSpec>(ApplyProvider, "acta", 2, 3, ct);
            await RunScriptAsync(connectionString, script, ct);
            await ScriptProvisionedRuntime.AssertSucceededAsync<SqliteProvisionScriptSpec>(ApplyProvider, "acta", job, 5, ct);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var file in new[] { path, path + "-wal", path + "-shm" })
            {
                try
                {
                    File.Delete(file);
                }
                catch (IOException) { }
            }
        }
    }

    private static async Task RunScriptAsync(string connectionString, string script, CancellationToken ct)
    {
        await using var conn = new SqliteConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var provision = conn.CreateCommand();
        provision.CommandText = script;
        await ExecuteToEndAsync(provision, ct);
    }

    /// <summary>
    /// Runs the script and reads every result to its last row. The script's journal-mode PRAGMA returns a row, and
    /// Microsoft.Data.Sqlite raises a failing statement, or a failing row, only when it is reached.
    /// </summary>
    private static async Task ExecuteToEndAsync(SqliteCommand script, CancellationToken ct)
    {
        await using var reader = await script.ExecuteReaderAsync(ct);
        do
        {
            while (await reader.ReadAsync(ct)) { }
        } while (await reader.NextResultAsync(ct));
    }
}
