using System.Data;
using System.Reflection;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace Acta.SqlServer;

/// <summary>
/// Applies this package's migrations on SQL Server, each file split into its <c>GO</c> batches.
/// </summary>
internal sealed class SqlServerSchemaMigrator(SqlProviderOptions options, ILogger<SqlServerSchemaMigrator>? log = null)
    : SchemaBootstrap(options, log)
{
    /// <summary>
    /// The Microsoft.Data.SqlClient majors the SQL Server suite has run on with this package as it ships. A major joins
    /// only after such a run. <c>DriverMajorParityTests</c> fails the build when the floor or the version pinned in
    /// <c>Directory.Packages.props</c> is of a major missing here.
    /// </summary>
    internal static readonly int[] CertifiedDriverMajors = [6, 7, 8];

    internal const string DialectToken = "mssql";

    private const int OpenAttempts = 60;

    internal static readonly Assembly ProviderAssembly = typeof(SqlServerSchemaMigrator).Assembly;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(500);

    private readonly int _retryAttempts = options.Advanced.DeadlockRetryAttempts;

    protected override Assembly DriverAssembly => typeof(SqlConnection).Assembly;

    protected override int[] CertifiedMajors => CertifiedDriverMajors;

    protected override Task<IReadOnlyList<string>> ApplyOnStartupAsync(string connectionString, string schemaName, CancellationToken ct) =>
        EnsureDatabaseAndApplyAsync(connectionString, schemaName, _retryAttempts, ct);

    protected override Task<IReadOnlyList<string>> ApplyOnDeployAsync(string connectionString, string schemaName, CancellationToken ct) =>
        ApplyToDatabaseAsync(connectionString, schemaName, _retryAttempts, ct);

    protected override Task PreflightOnStartupAsync(string connectionString, string schemaName, CancellationToken ct) =>
        PreflightAsync(connectionString, schemaName, ct);

    /// <summary>
    /// Dev convenience: connects to master, creates the database if it is missing, then runs <see cref="ApplyToDatabaseAsync"/>.
    /// A database it creates gets READ_COMMITTED_SNAPSHOT at once, as EF Core's database creator does; an existing one keeps
    /// its setting and may have any name. A deploy step applies to a database infrastructure created.
    /// </summary>
    public static async Task<IReadOnlyList<string>> EnsureDatabaseAndApplyAsync(
        string connectionString,
        string schemaName,
        int retryAttempts,
        CancellationToken ct
    )
    {
        var databaseName = RequireDatabase(connectionString);
        SqlIdentifierSyntax.ValidateBareIdentifier(schemaName, nameof(schemaName));

        // Unpooled, so the session ends with the connection and its creation lock with it, however the batch ends.
        var masterBuilder = new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master", Pooling = false };
        await using (var master = new SqlConnection(masterBuilder.ConnectionString))
        {
            await master.OpenAsync(ct);
            await using var probe = master.CreateCommand();
            // One installer at a time creates the database and switches it, under a session lock since CREATE DATABASE runs
            // in no transaction: two that create one name at once do not leave the later one a 1801 to catch, SQL Server
            // ends its command with a severe error. The next installer takes the lock once the switch is done and finds
            // the database there.
            probe.CommandText = """
                DECLARE @rc INT;
                EXEC @rc = sp_getapplock @p_lock, 'Exclusive', 'Session', -1;
                IF @rc < 0
                    THROW 50000, 'sp_getapplock failed acquiring the Acta database creation lock', 1;
                SELECT DB_ID(@p_database);
                """;
            probe.CommandTimeout = SchemaMigrations.CommandTimeoutSeconds;
            probe.Parameters.Add(new SqlParameter("@p_lock", SqlDbType.NVarChar) { Value = CreationLock(databaseName) });
            probe.Parameters.Add(new SqlParameter("@p_database", SqlDbType.NVarChar) { Value = databaseName });
            if (await probe.ExecuteScalarAsync(ct) is DBNull)
            {
                SqlIdentifierSyntax.ValidateDatabaseName(databaseName, nameof(databaseName));
                await using var create = master.CreateCommand();
                // CREATE DATABASE takes no parameter; ValidateDatabaseName rejects ' and ], so the name breaks out of
                // neither the brackets nor the literal. XACT_ABORT ends the batch at a failed CREATE, before it switches
                // a database it did not make.
                create.CommandText = $"""
                    SET XACT_ABORT ON;
                    CREATE DATABASE [{databaseName}];
                    IF SERVERPROPERTY('EngineEdition') <> 5 -- Azure SQL Database creates it with the option on
                        EXEC (N'ALTER DATABASE [{databaseName}] SET READ_COMMITTED_SNAPSHOT ON');
                    """;
                create.CommandTimeout = SchemaMigrations.CommandTimeoutSeconds;
                await create.ExecuteNonQueryAsync(ct);
            }
        }

        // master proved the login, so a refused one here is the new database still closed to logins: wait it out. Both
        // numbers are login errors, so nothing has run when they fire.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await ApplyToDatabaseAsync(connectionString, schemaName, retryAttempts, ct);
            }
            catch (SqlException ex) when (attempt < OpenAttempts && ex.Number is 4060 or 18456)
            {
                await Task.Delay(RetryDelay, ct);
            }
        }
    }

    /// <summary>The application lock, taken in master, under which one installer at a time creates <paramref name="databaseName"/>.</summary>
    internal static string CreationLock(string databaseName) => $"acta.create-database.{databaseName}";

    /// <summary>The database the connection string names, refused before anything opens when it names none.</summary>
    internal static string RequireDatabase(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var database = new SqlConnectionStringBuilder(connectionString).InitialCatalog;
        return string.IsNullOrWhiteSpace(database)
            ? throw new ArgumentException(
                "The connection string must name the database to install into (Initial Catalog); without one SQL Server opens the login's default database.",
                nameof(connectionString)
            )
            : database;
    }

    /// <summary>
    /// The target-database step every SQL Server apply runs: open the database, run <see cref="InstallSql.SqlServerGuard"/>, apply. It opens
    /// nothing but the target, so it never needs master. Behind <c>SqlServerMigrations.ApplyAsync</c> and <c>jobs migrate</c>.
    /// An apply chosen as a deadlock victim rolled back whole and runs again, up to <paramref name="retryAttempts"/> attempts.
    /// </summary>
    internal static async Task<IReadOnlyList<string>> ApplyToDatabaseAsync(
        string connectionString,
        string schema,
        int retryAttempts,
        CancellationToken ct
    )
    {
        // Before anything opens, so a refused argument changes nothing.
        RequireDatabase(connectionString);
        SqlIdentifierSyntax.ValidateBareIdentifier(schema, nameof(schema));

        // Unpooled: after a rejected login the pool answers every open with the cached error for its blocking period, which
        // would outlast the development path's retry.
        var unpooled = new SqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString;
        return await DeadlockRetry.RunAsync(
            async token =>
            {
                await using var conn = new SqlConnection(unpooled);
                await conn.OpenAsync(token);
                await using (var guard = conn.CreateCommand())
                {
                    guard.CommandTimeout = SchemaMigrations.CommandTimeoutSeconds;
                    guard.CommandText = InstallSql.SqlServerGuard;
                    await guard.ExecuteNonQueryAsync(token);
                }

                return await SchemaMigrations.ApplyAsync(conn, schema, DialectToken, ProviderAssembly, InstallTransaction.Plain, token);
            },
            new SqlServerDialect().IsTransientConflict,
            retryAttempts,
            ct
        );
    }

    /// <summary>
    /// Read-only migration-history preflight against the configured database. Connects to the target
    /// catalog directly - no master connection, no CREATE DATABASE - because a host that does not
    /// apply migrations has no business doing either.
    /// </summary>
    public static async Task PreflightAsync(string connectionString, string schemaName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        SqlIdentifierSyntax.ValidateBareIdentifier(schemaName, nameof(schemaName));

        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await SchemaMigrations.PreflightAsync(conn, schemaName, DialectToken, ProviderAssembly, ct);
    }
}
