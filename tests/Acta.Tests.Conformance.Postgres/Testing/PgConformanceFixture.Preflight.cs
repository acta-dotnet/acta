using System.Data.Common;
using Acta.Postgres;
using Acta.Tests.Conformance.Testing;
using Npgsql;

namespace Acta.Tests.Conformance.Postgres.Testing;

/// <summary>
/// PostgreSQL side of the schema bootstrap hooks. A probe is a throwaway schema in the test database
/// carrying at most a <c>migrations</c> table, so it never disturbs <c>acta_test</c>.
/// </summary>
public sealed partial class PgConformanceFixture
{
    public string DialectToken => "pg";

    public object CreateBootstrap(string connectionString, string schemaName) =>
        new PostgresSchemaMigrator(new SqlProviderOptions { ConnectionString = connectionString, Schema = schemaName });

    public async Task<DbConnection> OpenConnectionAsync(string connectionString, CancellationToken ct)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        return connection;
    }

    public Task RunInMigrationTransactionAsync(
        string connectionString,
        Func<DbConnection, DbTransaction, CancellationToken, Task> work,
        CancellationToken ct
    ) =>
        TestDdl.RunAsync(() =>
            RetryDdlAsync(async () =>
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync(ct);
                var install = await PostgresSchemaMigrator.PrepareInstallAsync(connection, ct);
                await using var tx = await connection.BeginTransactionAsync(install.Isolation, ct);
                if (install.PrepareAsync is not null)
                {
                    await install.PrepareAsync(tx, ct);
                }

                await work(connection, tx, ct);
            })
        );

    public Task ApplyMigrationsAsync(string connectionString, string schemaName, CancellationToken ct) =>
        TestDdl.RunAsync(async () =>
        {
            await PostgresMigrations.ApplyAsync(connectionString, schemaName, ct);
            await CountDownIdsAsync(connectionString, schemaName, ct);
        });

    /// <summary>
    /// With <c>ACTA_TEST_PG_IDS=countdown</c>, the ids of <c>jobs</c>, <c>events</c> and <c>alerts</c> in a schema the fixture
    /// installs count down from 4,000,000,000,000,000, so a rule that reads id order as write order fails. The start is above
    /// any id an ascending install handed out, far from the floor of 1, and below 2^53, where a JSON number stays exact. A
    /// schema that counts down already is left as it is: a second restart would hand out its ids again.
    /// </summary>
    internal static async Task CountDownIdsAsync(string connectionString, string schemaName, CancellationToken ct)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("ACTA_TEST_PG_IDS"), "countdown", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"SELECT seqincrement FROM pg_sequence WHERE seqrelid = pg_get_serial_sequence('{schemaName}.jobs', 'job_id')::regclass";
        if ((long)(await cmd.ExecuteScalarAsync(ct))! < 0)
        {
            return;
        }

        cmd.CommandText = $"""
            ALTER TABLE {schemaName}.jobs ALTER COLUMN job_id SET INCREMENT BY -1 SET MINVALUE 1 RESTART WITH 4000000000000000;
            ALTER TABLE {schemaName}.events ALTER COLUMN event_id SET INCREMENT BY -1 SET MINVALUE 1 RESTART WITH 4000000000000000;
            ALTER TABLE {schemaName}.alerts ALTER COLUMN alert_id SET INCREMENT BY -1 SET MINVALUE 1 RESTART WITH 4000000000000000;
            """;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async ValueTask<IMigrationHistoryProbe> CreateHistoryProbeAsync(IReadOnlyList<string>? history)
    {
        var connectionString = IntegrationConfig.PostgresConnectionString!;
        var schema = $"acta_preflight_{Guid.NewGuid():N}"[..30];

        // Every statement is guarded, so a replay passes over what an aborted attempt left.
        await TestDdl.RunAsync(() =>
            RetryDdlAsync(async () =>
            {
                await using var conn = new NpgsqlConnection(connectionString);
                await conn.OpenAsync();
                // The schema always exists; the migrations table inside it does not, which is what separates a
                // never-provisioned database from one holding the wrong history.
                await ExecuteDdlAsync(conn, $"CREATE SCHEMA IF NOT EXISTS {schema};");
                if (history is null)
                {
                    return;
                }

                // The provider's own migrations table DDL, not a copy of it, so the probe cannot drift from the
                // table the real migration runner creates.
                await ExecuteDdlAsync(conn, MigrationLedgerDdl.For(DialectToken, schema));
                foreach (var name in history)
                {
                    await using var insert = conn.CreateCommand();
                    insert.CommandText = $"INSERT INTO {schema}.migrations (name) VALUES (@name) ON CONFLICT (name) DO NOTHING;";
                    insert.Parameters.AddWithValue("@name", name);
                    await insert.ExecuteNonQueryAsync();
                }
            })
        );

        return new PgHistoryProbe(connectionString, schema);
    }

    private sealed class PgHistoryProbe(string connectionString, string schema) : IMigrationHistoryProbe
    {
        public string ConnectionString => connectionString;

        public string SchemaName => schema;

        public async ValueTask DisposeAsync() =>
            await TestDdl.RunAsync(() =>
                RetryDdlAsync(async () =>
                {
                    await using var conn = new NpgsqlConnection(connectionString);
                    await conn.OpenAsync();
                    await ExecuteDdlAsync(conn, $"DROP SCHEMA IF EXISTS {schema} CASCADE;");
                })
            );
    }
}
