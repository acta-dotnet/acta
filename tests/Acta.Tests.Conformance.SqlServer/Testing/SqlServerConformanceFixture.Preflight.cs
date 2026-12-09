using System.Data.Common;
using Acta.SqlServer;
using Acta.Tests.Conformance.Testing;
using Microsoft.Data.SqlClient;

namespace Acta.Tests.Conformance.SqlServer.Testing;

/// <summary>
/// SQL Server side of the schema bootstrap hooks. A probe is a throwaway schema in the test database
/// carrying at most a <c>migrations</c> table, so it never disturbs <c>acta_test</c>.
/// </summary>
public sealed partial class SqlServerConformanceFixture
{
    public string DialectToken => "mssql";

    public object CreateBootstrap(string connectionString, string schemaName) =>
        new SqlServerSchemaMigrator(new SqlProviderOptions { ConnectionString = connectionString, Schema = schemaName });

    public async Task<DbConnection> OpenConnectionAsync(string connectionString, CancellationToken ct)
    {
        var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        return connection;
    }

    public Task RunInMigrationTransactionAsync(
        string connectionString,
        Func<DbConnection, DbTransaction, CancellationToken, Task> work,
        CancellationToken ct
    ) =>
        TestDdl.RunAsync(async () =>
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(ct);
            await using var tx = await connection.BeginTransactionAsync(ct);
            await work(connection, tx, ct);
        });

    public Task ApplyMigrationsAsync(string connectionString, string schemaName, CancellationToken ct) =>
        TestDdl.RunAsync(async () =>
        {
            await SqlServerMigrations.ApplyAsync(connectionString, schemaName, ct);
            await CountDownIdsAsync(connectionString, schemaName, ct);
        });

    /// <summary>
    /// With <see cref="IntegrationConfig.SqlServerIdsCountDown"/>, the <c>jobs</c> ids of a schema the fixture installs count
    /// down from the top of their sequence in each id range, so a rule that reads id order as write order fails. The other
    /// tables keep their identities, which cannot count down once created. A schema that counts down already is left as it
    /// is: a second restart would hand out its ids again.
    /// </summary>
    internal static async Task CountDownIdsAsync(string connectionString, string schemaName, CancellationToken ct)
    {
        if (!IntegrationConfig.SqlServerIdsCountDown)
        {
            return;
        }

        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            IF (SELECT CAST(increment AS BIGINT) FROM sys.sequences WHERE object_id = OBJECT_ID(N'{schemaName}.jobs_job_id_seq')) > 0
                ALTER SEQUENCE {schemaName}.jobs_job_id_seq INCREMENT BY -1 MINVALUE 1 RESTART WITH 99999999999999;
            """;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async ValueTask<IMigrationHistoryProbe> CreateHistoryProbeAsync(IReadOnlyList<string>? history) =>
        await TestDdl.RunAsync(() => CreateHistoryProbeCoreAsync(history));

    private async Task<IMigrationHistoryProbe> CreateHistoryProbeCoreAsync(IReadOnlyList<string>? history)
    {
        var connectionString = new SqlConnectionStringBuilder(IntegrationConfig.SqlServerConnectionString!)
        {
            TrustServerCertificate = true,
        }.ConnectionString;
        var schema = $"acta_preflight_{Guid.NewGuid():N}"[..30];

        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        await using (var create = conn.CreateCommand())
        {
            // The schema always exists; the migrations table inside it does not, which is what separates a
            // never-provisioned database from one holding the wrong history. CREATE SCHEMA must be
            // the only statement in its batch, so it goes through EXEC.
            create.CommandText = $"EXEC (N'CREATE SCHEMA {schema}');";
            await create.ExecuteNonQueryAsync();
        }

        if (history is not null)
        {
            // The provider's own migrations table DDL, not a copy of it, so the probe cannot drift from the
            // table the real migration runner creates.
            await using (var ledger = conn.CreateCommand())
            {
                ledger.CommandText = MigrationLedgerDdl.For(DialectToken, schema);
                await ledger.ExecuteNonQueryAsync();
            }

            foreach (var name in history)
            {
                await using var insert = conn.CreateCommand();
                insert.CommandText = $"INSERT INTO {schema}.migrations (name) VALUES (@name);";
                insert.Parameters.AddWithValue("@name", name);
                await insert.ExecuteNonQueryAsync();
            }
        }

        return new SqlServerHistoryProbe(connectionString, schema);
    }

    private sealed class SqlServerHistoryProbe(string connectionString, string schema) : IMigrationHistoryProbe
    {
        public string ConnectionString => connectionString;

        public string SchemaName => schema;

        /// <summary>
        /// Drops whatever the spec installed: SQL Server drops a schema only once it is empty, and a cleanup that
        /// threw over a schema with tables left would hide the spec's own failure.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            await ReadCatalogAsync(DropAsync);

            async ValueTask<bool> DropAsync()
            {
                await using var conn = new SqlConnection(connectionString);
                await conn.OpenAsync();
                await TestSchemaDropper.DropSchemaAsync(conn, "mssql", schema, CancellationToken.None);
                return true;
            }
        }
    }
}
