using System.Data;
using Acta.SqlServer;
using Acta.Tests.Conformance.Testing;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Acta.Tests.Conformance.SqlServer.Testing;

/// <summary>
/// SQL Server-backed handle to the shared <c>acta_test</c> schema. Delegates migration apply to
/// <see cref="SqlServerSchemaMigrator"/> and upserts the test assembly's framework
/// <c>namespaces</c> row on first touch.
/// </summary>
/// <remarks>
/// The first <see cref="CreateAsync"/> call ensures the <c>acta_test</c> schema exists with the
/// migrations applied, then idempotently inserts the framework namespace row; later calls reuse the
/// successful connection string. <see cref="DisposeAsync"/> is a no-op so rows persist for inspection.
/// </remarks>
public sealed class SqlServerIntegrationSchema : IIntegrationSchema
{
    // Unique per test run: the append-only acta_test schema keeps rows across runs, so a fixed name
    // would be re-touched every run. A per-run name plus the race-safe ensure-exists below keep that
    // collision-free even after an explicit schema reset.
    private static readonly string FrameworkNamespaceName = "acta-tests-" + Guid.NewGuid().ToString("N");

    // xUnit runs test classes in parallel. Serialize cold bootstrap inside this process so a missing
    // acta-test database is created/applied once; cache only success so transient SQL Server startup
    // failures can retry on the next first-touch.
    private static readonly SemaphoreSlim s_bootstrapGate = new(1, 1);
    private static string? s_bootstrappedConnectionString;

    private SqlServerIntegrationSchema(string connectionString)
    {
        ConnectionString = connectionString;
    }

    public string SchemaName => IntegrationConfig.TestSchemaName;

    public string ConnectionString { get; }

    public static async ValueTask<IIntegrationSchema> CreateAsync()
    {
        if (s_bootstrappedConnectionString is { } cached)
        {
            return new SqlServerIntegrationSchema(cached);
        }

        await s_bootstrapGate.WaitAsync();
        try
        {
            s_bootstrappedConnectionString ??= await BootstrapAsync();

            return new SqlServerIntegrationSchema(s_bootstrappedConnectionString);
        }
        finally
        {
            s_bootstrapGate.Release();
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static async Task<string> BootstrapAsync()
    {
        var adminConn = IntegrationConfig.SqlServerConnectionString;
        if (string.IsNullOrWhiteSpace(adminConn))
        {
            Assert.Skip("SQL Server integration tests require ACTA_TEST_MSSQL.");
        }

        // The wait for a pooled connection is a guarded wait like any other: the suite starts every test at once on one
        // pool, so the last in line waits its turn for seconds, and for longer on a loaded box.
        var builder = new SqlConnectionStringBuilder(adminConn)
        {
            TrustServerCertificate = true,
            ConnectTimeout = (int)SpecWaits.Gate.TotalSeconds,
        };
        var connectionString = builder.ConnectionString;

        EnsureTestTarget(builder.InitialCatalog, IntegrationConfig.TestSchemaName);

        if (IntegrationConfig.SqlServerRcsiOff)
        {
            await TestDdl.RunAsync(() => DropRcsiOffCatalogAsync(builder));
        }

        // Ensure the database exists with the migrations applied, behind the test DDL gate.
        await TestDdl.RunAsync(async () =>
        {
            await SqlServerSchemaMigrator.EnsureDatabaseAndApplyAsync(
                connectionString,
                IntegrationConfig.TestSchemaName,
                retryAttempts: 1,
                CancellationToken.None
            );
            await SqlServerConformanceFixture.CountDownIdsAsync(connectionString, IntegrationConfig.TestSchemaName, CancellationToken.None);
        });

        await using (var conn = new SqlConnection(connectionString))
        {
            await conn.OpenAsync();

            if (IntegrationConfig.SqlServerRcsiOff)
            {
                await using var rcsi = conn.CreateCommand();
                rcsi.CommandText =
                    "IF (SELECT is_read_committed_snapshot_on FROM sys.databases WHERE database_id = DB_ID()) = 1 "
                    + "ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT OFF WITH ROLLBACK IMMEDIATE; "
                    // The specs' own reads of the ledger ask for snapshot isolation by name (DbFrom.ReadAsync).
                    + "ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON;";
                await rcsi.ExecuteNonQueryAsync();
                // ROLLBACK IMMEDIATE ended the provisioning's pooled sessions; drop them so no spec draws a dead one.
                SqlConnection.ClearAllPools();
            }

            await TurnOnOptimizedLockingAsync(conn);

            // Read the namespace id headroom before adding this run's own row, so a bootstrap that
            // is about to fail the check doesn't spend one more id on its way out.
            await ThrowIfNamespaceIdSpaceExhaustedAsync(conn);

            await UpsertFrameworkNamespaceAsync(conn);
        }

        return connectionString;
    }

    /// <summary>
    /// Turns optimized locking on where the server offers it as an option, SQL Server 2025 and later, so the suite covers
    /// the locking Azure SQL Database always runs; the older majors cover the suite without it.
    /// </summary>
    private static async Task TurnOnOptimizedLockingAsync(SqlConnection conn)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            IF CAST(SERVERPROPERTY('ProductMajorVersion') AS INT) >= 17 AND DATABASEPROPERTYEX(DB_NAME(), 'IsOptimizedLockingOn') = 0
            BEGIN
                EXEC (N'ALTER DATABASE CURRENT SET ACCELERATED_DATABASE_RECOVERY = ON WITH ROLLBACK IMMEDIATE;');
                EXEC (N'ALTER DATABASE CURRENT SET OPTIMIZED_LOCKING = ON WITH ROLLBACK IMMEDIATE;');
            END
            """;
        await cmd.ExecuteNonQueryAsync();
        // ROLLBACK IMMEDIATE ended the provisioning's pooled sessions; drop them so no spec draws a dead one.
        SqlConnection.ClearAllPools();
    }

    /// <summary>
    /// Drops the read-committed-snapshot-off catalog, so each such run provisions it afresh: rows a catalog piles up
    /// across runs turn plans into scans, which the option off makes locking reads.
    /// </summary>
    private static async Task DropRcsiOffCatalogAsync(SqlConnectionStringBuilder target)
    {
        // The catalog itself must name a test: the schema check before it passes for any catalog holding acta_test.
        if (
            !target.InitialCatalog.EndsWith("-rcsioff", StringComparison.Ordinal)
            || !target.InitialCatalog.Contains("test", StringComparison.OrdinalIgnoreCase)
        )
        {
            throw new InvalidOperationException($"Refusing to drop '{target.InitialCatalog}': only an -rcsioff test catalog is dropped.");
        }

        var master = new SqlConnectionStringBuilder(target.ConnectionString) { InitialCatalog = "master" };
        await using var conn = new SqlConnection(master.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            IF DB_ID(@name) IS NOT NULL
            BEGIN
                DECLARE @sql NVARCHAR(MAX) = N'ALTER DATABASE ' + QUOTENAME(@name) + N' SET SINGLE_USER WITH ROLLBACK IMMEDIATE; '
                    + N'DROP DATABASE ' + QUOTENAME(@name) + N';';
                EXEC (@sql);
            END
            """;
        cmd.Parameters.Add(new SqlParameter("@name", SqlDbType.NVarChar, 128) { Value = target.InitialCatalog });
        await cmd.ExecuteNonQueryAsync();
        // The drop ended every session in the catalog; drop the pooled ones so the provisioning draws none.
        SqlConnection.ClearAllPools();
    }

    private static async Task ThrowIfNamespaceIdSpaceExhaustedAsync(SqlConnection conn)
    {
        // IDENT_CURRENT reads the identity allocator's own high-water mark rather than MAX(namespace_id), so a
        // namespace row removed by an explicit reset doesn't understate how much of the int space
        // is spent - ids are never reused. On a brand-new table (no row ever inserted) it
        // returns the identity seed (1), not 0 or NULL; that reads as "1 consumed", which is nowhere
        // near NamespaceIdBudget.Threshold, so a fresh database never trips the check.
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT IDENT_CURRENT('{IntegrationConfig.TestSchemaName}.namespaces');";
        var result = await cmd.ExecuteScalarAsync();
        var consumedIds = result is null or DBNull ? 0L : Convert.ToInt64(result);
        NamespaceIdBudget.ThrowIfExhausted("SQL Server", consumedIds);
    }

    private static async Task UpsertFrameworkNamespaceAsync(SqlConnection conn)
    {
        // The namespaces.namespace_id column is IDENTITY; the framework namespace row is upserted by name.
        // Race-safe ensure-exists as ONE atomic statement: UPDLOCK + HOLDLOCK takes a key-range lock on
        // ux_namespaces_name that is held through the INSERT. An IF NOT EXISTS ... INSERT would release
        // the check's lock before the INSERT and still race. Mirrors Postgres ON CONFLICT (namespace_name) DO NOTHING.
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO {IntegrationConfig.TestSchemaName}.namespaces
                (namespace_name, owner_team, description, namespace_status_code, created_at_utc, modified_at_utc, version)
            SELECT @name, NULL, NULL, 10, @now, @now, 0
            WHERE NOT EXISTS (
                SELECT 1 FROM {IntegrationConfig.TestSchemaName}.namespaces WITH (UPDLOCK, HOLDLOCK)
                 WHERE namespace_name = @name);
            """;
        cmd.Parameters.Add(new SqlParameter("@name", SqlDbType.VarChar, 64) { Value = FrameworkNamespaceName });
        cmd.Parameters.Add(new SqlParameter("@now", SqlDbType.DateTime2) { Value = DateTime.UtcNow });
        await cmd.ExecuteNonQueryAsync();
    }

    private static void EnsureTestTarget(string databaseName, string schemaName)
    {
        // Safety rail: refuse to bootstrap unless either the database name or the schema name
        // contains "test". Guards against pointing tests at a production catalog by mistake.
        if (
            databaseName.Contains("test", StringComparison.OrdinalIgnoreCase)
            || schemaName.Contains("test", StringComparison.OrdinalIgnoreCase)
        )
        {
            return;
        }

        throw new InvalidOperationException(
            $"Refusing to bootstrap tests against database '{databaseName}' / schema '{schemaName}': "
                + "either the database name or the schema name must contain 'test'."
        );
    }
}
