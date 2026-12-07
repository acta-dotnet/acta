using Acta.Postgres;
using Acta.Tests.Conformance.Testing;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace Acta.Tests.Conformance.Postgres.Testing;

/// <summary>
/// PostgreSQL-backed handle to the shared <c>acta_test</c> schema. Delegates migration apply to
/// <see cref="PostgresSchemaMigrator"/> and upserts the test assembly's framework <c>namespaces</c>
/// row on first touch.
/// </summary>
/// <remarks>
/// The first successful bootstrap is cached; <see cref="DisposeAsync"/> is a no-op so rows persist for
/// inspection.
/// </remarks>
public sealed class PgIntegrationSchema : IIntegrationSchema
{
    // Unique per test run so the append-only acta_test schema gets a fresh framework namespace each run
    // rather than re-touching a fixed name.
    private static readonly string FrameworkNamespaceName = "acta-tests-" + Guid.NewGuid().ToString("N");

    // xUnit runs test classes in parallel. Serialize cold bootstrap inside this process so a missing
    // acta-test database is created/applied once; cache only success so transient Postgres startup
    // failures can retry on the next first-touch.
    private static readonly SemaphoreSlim s_bootstrapGate = new(1, 1);
    private static string? s_bootstrappedConnectionString;

    private PgIntegrationSchema(string connectionString)
    {
        ConnectionString = connectionString;
    }

    public string SchemaName => IntegrationConfig.TestSchemaName;

    public string ConnectionString { get; }

    public static async ValueTask<IIntegrationSchema> CreateAsync()
    {
        if (s_bootstrappedConnectionString is { } cached)
        {
            return new PgIntegrationSchema(cached);
        }

        await s_bootstrapGate.WaitAsync();
        try
        {
            s_bootstrappedConnectionString ??= await BootstrapAsync();

            return new PgIntegrationSchema(s_bootstrappedConnectionString);
        }
        finally
        {
            s_bootstrapGate.Release();
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static async Task<string> BootstrapAsync()
    {
        var adminConn = IntegrationConfig.PostgresConnectionString;
        if (string.IsNullOrWhiteSpace(adminConn))
        {
            Assert.Skip("Postgres integration tests require ACTA_TEST_PG.");
        }

        // The wait for a pooled connection is a guarded wait like any other: the suite starts every test at once on one
        // pool, so the last in line waits its turn for seconds, and for longer on a loaded box.
        var adminBuilder = new NpgsqlConnectionStringBuilder(adminConn) { Timeout = (int)SpecWaits.Gate.TotalSeconds };

        EnsureTestTarget(adminBuilder.Database ?? string.Empty, IntegrationConfig.TestSchemaName);

        var sessionBuilder = new NpgsqlConnectionStringBuilder(adminBuilder.ConnectionString)
        {
            SearchPath = IntegrationConfig.TestSchemaName,
        };
        var connectionString = sessionBuilder.ConnectionString;

        // Ensure the test database exists (create if missing) and apply the schema, matching the SQL
        // Server fixture; docker-compose only provisions the everyday acta-dev database, not acta-test.
        await PostgresSchemaMigrator.EnsureDatabaseAndApplyAsync(
            adminBuilder.ConnectionString,
            IntegrationConfig.TestSchemaName,
            new SqlProviderOptions().Advanced.DeadlockRetryAttempts,
            CancellationToken.None
        );
        await PgConformanceFixture.CountDownIdsAsync(
            adminBuilder.ConnectionString,
            IntegrationConfig.TestSchemaName,
            CancellationToken.None
        );

        await using (var conn = new NpgsqlConnection(adminBuilder.ConnectionString))
        {
            await conn.OpenAsync();
            await IntegrationConfig.ReadPostgresServerAsync(conn);

            // Read the namespace id headroom before adding this run's own row, so a bootstrap that
            // is about to fail the check doesn't spend one more id on its way out.
            await ThrowIfNamespaceIdSpaceExhaustedAsync(conn);

            await UpsertFrameworkNamespaceAsync(conn);
        }

        return connectionString;
    }

    private static async Task ThrowIfNamespaceIdSpaceExhaustedAsync(NpgsqlConnection conn)
    {
        // pg_get_serial_sequence resolves the sequence backing namespaces.namespace_id instead of hardcoding
        // "namespaces_id_seq", which would silently stop tracking consumption if the column's default
        // were ever redefined. pg_sequence_last_value returns NULL - not 1 - for a sequence that has
        // never been advanced (is_called = false), which is exactly the "zero consumed" reading a
        // brand-new acta_test schema needs. CockroachDB has no text overload of it, hence the cast.
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"SELECT pg_sequence_last_value(pg_get_serial_sequence('{IntegrationConfig.TestSchemaName}.namespaces', 'namespace_id')::regclass);";
        var result = await cmd.ExecuteScalarAsync();
        var consumedIds = result is null or DBNull ? 0L : (long)result;
        NamespaceIdBudget.ThrowIfExhausted("PostgreSQL", consumedIds);
    }

    private static async Task UpsertFrameworkNamespaceAsync(NpgsqlConnection conn)
    {
        // The namespaces.namespace_id column is GENERATED BY DEFAULT AS IDENTITY; upsert by name.
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO {IntegrationConfig.TestSchemaName}.namespaces
                (namespace_name, owner_team, description, namespace_status_code, created_at_utc, modified_at_utc, version)
            VALUES (@name, NULL, NULL, 10, @now, @now, 0)
            ON CONFLICT (namespace_name) DO NOTHING;
            """;
        cmd.Parameters.Add(new NpgsqlParameter("@name", NpgsqlDbType.Varchar) { Value = FrameworkNamespaceName });
        cmd.Parameters.Add(new NpgsqlParameter("@now", NpgsqlDbType.TimestampTz) { Value = DateTime.UtcNow });
        await cmd.ExecuteNonQueryAsync();
    }

    private static void EnsureTestTarget(string databaseName, string schemaName)
    {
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
