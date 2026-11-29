using System.Data.Common;
using Acta.Sqlite;
using Acta.Tests.Conformance.Testing;
using Microsoft.Data.Sqlite;

namespace Acta.Tests.Conformance.Sqlite.Testing;

/// <summary>
/// SQLite side of the schema bootstrap hooks. A probe is its own temp database file rather than a
/// prefix inside the shared one, so it starts empty.
/// </summary>
public sealed partial class SqliteConformanceFixture
{
    public string DialectToken => "sqlite";

    public object CreateBootstrap(string connectionString, string schemaName) =>
        new SqliteSchemaMigrator(new SqlProviderOptions { ConnectionString = connectionString, Schema = schemaName });

    public async Task<DbConnection> OpenConnectionAsync(string connectionString, CancellationToken ct)
    {
        var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(ct);
        return connection;
    }

    public async Task RunInMigrationTransactionAsync(
        string connectionString,
        Func<DbConnection, DbTransaction, CancellationToken, Task> work,
        CancellationToken ct
    )
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await work(connection, tx, ct);
    }

    public Task ApplyMigrationsAsync(string connectionString, string schemaName, CancellationToken ct) =>
        SqliteMigrations.ApplyAsync(connectionString, schemaName, ct);

    public async ValueTask<IMigrationHistoryProbe> CreateHistoryProbeAsync(IReadOnlyList<string>? history)
    {
        var path = Path.Combine(Path.GetTempPath(), $"acta-preflight-{Guid.NewGuid():N}.db");
        // Pooling off so the file is closed the moment each connection is, and the probe can delete
        // itself on dispose without racing a pooled handle.
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ConnectionString;

        await using var conn = new SqliteConnection(connectionString);
        await conn.OpenAsync();
        if (history is not null)
        {
            // The provider's own migrations table DDL, not a copy of it, so the probe cannot drift from the
            // table the real migration runner creates.
            await using (var ledger = conn.CreateCommand())
            {
                ledger.CommandText = MigrationLedgerDdl.For(DialectToken, IntegrationConfig.TestSchemaName);
                await ledger.ExecuteNonQueryAsync();
            }

            foreach (var name in history)
            {
                await using var insert = conn.CreateCommand();
                insert.CommandText =
                    $"INSERT INTO {SchemaQualifier.Qualify(DialectToken, IntegrationConfig.TestSchemaName, "migrations")} (name) VALUES (@name);";
                insert.Parameters.AddWithValue("@name", name);
                await insert.ExecuteNonQueryAsync();
            }
        }

        return new SqliteHistoryProbe(path, connectionString);
    }

    private sealed class SqliteHistoryProbe(string path, string connectionString) : IMigrationHistoryProbe
    {
        public string ConnectionString => connectionString;

        public string SchemaName => IntegrationConfig.TestSchemaName;

        public ValueTask DisposeAsync()
        {
            // Best-effort, like every other fixture teardown here: cleanup failing must not turn a
            // spec that already proved its point into a red run. Pooling=false closes the handle with
            // the connection, but a Windows scanner or indexer can still hold the file for a moment,
            // and the probe lives under the temp directory either way.
            try
            {
                File.Delete(path);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            return ValueTask.CompletedTask;
        }
    }
}
