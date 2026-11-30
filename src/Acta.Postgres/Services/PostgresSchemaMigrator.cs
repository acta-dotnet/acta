using System.Data;
using System.Globalization;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Acta.Postgres;

/// <summary>
/// Applies this package's migrations on PostgreSQL, each file as a single <c>NpgsqlCommand</c>.
/// </summary>
internal sealed class PostgresSchemaMigrator(SqlProviderOptions options, ILogger<PostgresSchemaMigrator>? log = null)
    : SchemaBootstrap(options, log)
{
    /// <summary>
    /// The Npgsql major this package is built and certified against. Bound to the <c>Npgsql</c>
    /// version pinned in <c>Directory.Packages.props</c>: <c>DriverMajorParityTests</c> fails the
    /// build if the two ever say different things, so bump them together and only after the suite has
    /// run against the new major.
    /// </summary>
    internal const int CertifiedDriverMajor = 10;

    internal const string DialectToken = "pg";
    private static readonly Assembly ProviderAssembly = typeof(PostgresSchemaMigrator).Assembly;

    private readonly int _retryAttempts = options.DeadlockRetryAttempts;

    protected override Assembly DriverAssembly => typeof(NpgsqlConnection).Assembly;

    protected override int CertifiedMajor => CertifiedDriverMajor;

    protected override Task<IReadOnlyList<string>> ApplyOnStartupAsync(string connectionString, string schemaName, CancellationToken ct) =>
        EnsureDatabaseAndApplyAsync(connectionString, schemaName, _retryAttempts, ct);

    protected override Task<IReadOnlyList<string>> ApplyOnDeployAsync(string connectionString, string schemaName, CancellationToken ct) =>
        ApplyToDatabaseAsync(connectionString, schemaName, _retryAttempts, ct);

    protected override Task PreflightOnStartupAsync(string connectionString, string schemaName, CancellationToken ct) =>
        PreflightAsync(connectionString, schemaName, ct);

    /// <summary>
    /// The deploy step's apply: opens the database the connection string names, never the maintenance database, and applies
    /// what it lacks. Behind <c>PostgresMigrations.ApplyAsync</c> and <c>jobs migrate</c>. An apply aborted over a transient
    /// conflict runs again whole, up to <paramref name="retryAttempts"/> attempts: where DDL is not transactional the failed
    /// attempt's objects stay and its history row does not, so each guard skips what exists.
    /// </summary>
    internal static async Task<IReadOnlyList<string>> ApplyToDatabaseAsync(
        string connectionString,
        string schema,
        int retryAttempts,
        CancellationToken ct
    )
    {
        RequireDatabase(connectionString);
        SqlIdentifierSyntax.ValidateBareIdentifier(schema, nameof(schema));

        var hosts = YugabyteCatalogConvergence.ParseMultiHostEndpoints(connectionString);
        var shipped = SchemaMigrations.Discover(ProviderAssembly);
        var server = PostgresServer.PostgreSql;
        long? targetCatalogVersion = null;
        long? expectedRoutines = null;

        var applied = await DeadlockRetry.RunAsync(
            async token =>
            {
                await using var conn = new NpgsqlConnection(connectionString);
                await conn.OpenAsync(token);
                await PostgresDialect.EnsureCockroachReadCommittedAsync(conn, token);
                server = await DetectServerAsync(conn, token);
                var install = CreateInstallTransaction(conn, server);
                var result =
                    server == PostgresServer.CockroachDb
                        ? await CockroachSchemaLock.RunWithUnlockedTablesAsync(
                            connectionString,
                            conn,
                            schema,
                            shipped,
                            retryAttempts,
                            () => SchemaMigrations.ApplyAsync(conn, schema, DialectToken, ProviderAssembly, install, token),
                            token
                        )
                        : await SchemaMigrations.ApplyAsync(conn, schema, DialectToken, ProviderAssembly, install, token);

                if (server == PostgresServer.YugabyteDb && hosts.Length > 1)
                {
                    // Read post-apply state on the exact node that applied DDL, with its own transient retry so a
                    // probe conflict never re-runs ApplyAsync.
                    (targetCatalogVersion, expectedRoutines) = await ReadYugabytePostApplyTargetAsync(
                        conn,
                        schema,
                        readRoutineCount: result.Count > 0,
                        retryAttempts,
                        token
                    );
                }

                return result;
            },
            ex =>
                new PostgresDialect().IsTransientConflict(ex)
                || (server == PostgresServer.CockroachDb && CockroachSchemaLock.IsSchemaLockedConflict(ex)),
            retryAttempts,
            ct
        );

        if (server == PostgresServer.YugabyteDb && hosts.Length > 1)
        {
            var expectedMigration = applied.Count > 0 ? applied[^1] : SchemaMigrations.Discover(ProviderAssembly)[^1].Name;
            await YugabyteCatalogConvergence.WaitForClusterAsync(
                connectionString,
                hosts,
                targetCatalogVersion,
                async (peerConn, commandTimeoutSeconds, token) =>
                {
                    if (
                        expectedRoutines is { } routines
                        && await CountSchemaRoutinesAsync(peerConn, schema, commandTimeoutSeconds, token) < routines
                    )
                    {
                        return false;
                    }

                    var names = (
                        await new SchemaOperations(
                            peerConn,
                            new SqlResourceCatalog(DialectToken, schema),
                            commandTimeoutSeconds
                        ).ListAppliedMigrationsAsync(transaction: null, token)
                    ).Names;
                    return names.Contains(expectedMigration);
                },
                $"schema '{schema}' migration '{expectedMigration}'",
                ct
            );
        }

        return applied;
    }

    private static async Task<(long? TargetCatalogVersion, long? ExpectedRoutines)> ReadYugabytePostApplyTargetAsync(
        NpgsqlConnection conn,
        string schema,
        bool readRoutineCount,
        int retryAttempts,
        CancellationToken ct
    )
    {
        try
        {
            return await DeadlockRetry.RunAsync(
                async token =>
                {
                    var target = await YugabyteCatalogConvergence.TryReadMasterCatalogVersionAsync(
                        conn,
                        SchemaMigrations.CommandTimeoutSeconds,
                        token
                    )
                        ?? await YugabyteCatalogConvergence.TryReadLocalCatalogVersionAsync(
                            conn,
                            SchemaMigrations.CommandTimeoutSeconds,
                            token
                        );
                    long? routines = readRoutineCount
                        ? await CountSchemaRoutinesAsync(conn, schema, SchemaMigrations.CommandTimeoutSeconds, token)
                        : null;
                    return (target, routines);
                },
                new PostgresDialect().IsTransientConflict,
                retryAttempts,
                ct
            );
        }
        catch (PostgresException ex) when (new PostgresDialect().IsTransientConflict(ex))
        {
            // Never let an exhausted probe conflict propagate into the outer ApplyAsync retry loop after commit.
            return (null, null);
        }
    }

    private static async Task<long> CountSchemaRoutinesAsync(
        NpgsqlConnection conn,
        string schema,
        int commandTimeoutSeconds,
        CancellationToken ct
    )
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT count(*) FROM pg_proc p INNER JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = @p_schema",
            conn
        )
        {
            CommandTimeout = commandTimeoutSeconds,
        };
        cmd.Parameters.Add(new NpgsqlParameter("@p_schema", NpgsqlTypes.NpgsqlDbType.Text) { Value = schema });
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// How the install's one transaction runs on the server <paramref name="connection"/> reaches: at Unspecified, which
    /// Npgsql begins as READ COMMITTED, on every server but CockroachDB. It commits as a statement under the provisioning
    /// timeout, as every statement before it runs: Npgsql bounds a transaction's own commit by the connection string's
    /// Command Timeout, and CockroachDB runs the install's schema changes at the commit.
    /// </summary>
    internal static async Task<InstallTransaction> PrepareInstallAsync(NpgsqlConnection connection, CancellationToken ct) =>
        CreateInstallTransaction(connection, await DetectServerAsync(connection, ct));

    internal static async Task<string?> ResolveTableSchemaAsync(NpgsqlConnection conn, string tableRef, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT n.nspname
            FROM pg_class c
            INNER JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE
                c.oid = to_regclass(@p_table_ref)
                AND c.relkind IN ('r', 'p')
            """,
            conn
        )
        {
            CommandTimeout = SchemaMigrations.CommandTimeoutSeconds,
        };
        cmd.Parameters.Add(new NpgsqlParameter("@p_table_ref", NpgsqlTypes.NpgsqlDbType.Text) { Value = tableRef });
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    internal static async Task<PostgresServer> DetectServerAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT version()", connection) { CommandTimeout = SchemaMigrations.CommandTimeoutSeconds };
        return ServerOf((string)(await cmd.ExecuteScalarAsync(ct))!);
    }

    internal static InstallTransaction CreateInstallTransaction(NpgsqlConnection connection, PostgresServer server) =>
        // CockroachDB commits an open transaction before each schema change while autocommit_before_ddl is on, which ends
        // the installer lock mid-install. With it off, a READ COMMITTED transaction answers DDL after any other statement
        // with "0A000: to use multi-statement transactions involving a schema change under weak isolation levels, enable
        // the autocommit_before_ddl setting" and turns SERIALIZABLE when DDL comes first, so the install runs SERIALIZABLE
        // there. SET LOCAL ends with the transaction, so a pooled session never carries it on, No Reset On Close or not.
        server == PostgresServer.CockroachDb
            ? new(
                IsolationLevel.Serializable,
                async (transaction, token) =>
                {
                    await using var set = new NpgsqlCommand(
                        "SET LOCAL autocommit_before_ddl = off",
                        connection,
                        (NpgsqlTransaction)transaction
                    )
                    {
                        CommandTimeout = SchemaMigrations.CommandTimeoutSeconds,
                    };
                    await set.ExecuteNonQueryAsync(token);
                },
                CommitAsStatement: true,
                VerifyAfterCommit: true
            )
            : new(IsolationLevel.Unspecified, PrepareAsync: null, CommitAsStatement: true);

    /// <summary>The server that answers <paramref name="version"/> to <c>SELECT version()</c>.</summary>
    internal static PostgresServer ServerOf(string version) =>
        version.StartsWith("CockroachDB", StringComparison.Ordinal) ? PostgresServer.CockroachDb
        : version.Contains("-YB-", StringComparison.Ordinal) ? PostgresServer.YugabyteDb
        : PostgresServer.PostgreSql;

    /// <summary>The database the connection string names, refused before anything opens when it names none.</summary>
    internal static string RequireDatabase(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var database = new NpgsqlConnectionStringBuilder(connectionString).Database;
        return string.IsNullOrWhiteSpace(database)
            ? throw new ArgumentException(
                "The connection string must name the database to install into (Database); without one Npgsql opens a database named after the user.",
                nameof(connectionString)
            )
            : database;
    }

    /// <summary>
    /// Dev convenience: connects to <c>postgres</c>, creates the target database if it is missing, then runs
    /// <see cref="ApplyToDatabaseAsync"/>. A deploy step applies to a database infrastructure created.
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
        SqlIdentifierSyntax.ValidateDatabaseName(databaseName, nameof(databaseName));

        var maintenanceBuilder = new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres" };
        await using (var maintenance = new NpgsqlConnection(maintenanceBuilder.ConnectionString))
        {
            await maintenance.OpenAsync(ct);
            await using var exists = maintenance.CreateCommand();
            exists.CommandTimeout = SchemaMigrations.CommandTimeoutSeconds;
            exists.CommandText = "SELECT 1 FROM pg_database WHERE datname = @db";
            exists.Parameters.Add(new NpgsqlParameter("@db", NpgsqlTypes.NpgsqlDbType.Text) { Value = databaseName });
            if (await exists.ExecuteScalarAsync(ct) is null)
            {
                await PostgresDialect.EnsureCockroachReadCommittedAsync(maintenance, ct);
                try
                {
                    await using var create = maintenance.CreateCommand();
                    create.CommandTimeout = SchemaMigrations.CommandTimeoutSeconds;
                    // CREATE DATABASE doesn't accept parameters; safe because databaseName is validated
                    // by ValidateDatabaseName (no quote characters) before interpolation.
                    create.CommandText = $"CREATE DATABASE \"{databaseName}\"";
                    await create.ExecuteNonQueryAsync(ct);
                }
                // A concurrent initializer (parallel test assemblies share one target database) can
                // create it between our check and create. PG reports the loser of the race as either
                // DuplicateDatabase or, when both pass the existence check and collide on the catalog
                // insert, a UniqueViolation on pg_database_datname_index. Both mean it now exists.
                catch (PostgresException ex)
                    when (ex.SqlState == PostgresErrorCodes.DuplicateDatabase || ex.SqlState == PostgresErrorCodes.UniqueViolation) { }
            }
        }

        return await ApplyToDatabaseAsync(connectionString, schemaName, retryAttempts, ct);
    }

    /// <summary>
    /// Read-only migration-history preflight against the configured database. Connects to the target
    /// directly - it neither creates the database nor touches the maintenance connection, because a
    /// host that does not apply migrations has no business doing either.
    /// </summary>
    public static async Task PreflightAsync(string connectionString, string schemaName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        SqlIdentifierSyntax.ValidateBareIdentifier(schemaName, nameof(schemaName));

        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await PostgresDialect.EnsureCockroachReadCommittedAsync(conn, ct);
        await SchemaMigrations.PreflightAsync(conn, schemaName, DialectToken, ProviderAssembly, ct);
    }

    public static async Task ResetSchemaAsync(NpgsqlConnection connection, string schemaName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        SqlIdentifierSyntax.ValidateBareIdentifier(schemaName, nameof(schemaName));
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(ct);
        }

        await SchemaMigrations.ResetSchemaAsync(
            connection,
            schemaName,
            DialectToken,
            ProviderAssembly,
            await PrepareInstallAsync(connection, ct),
            ct
        );
    }

    /// <summary>
    /// Drops the schema and everything in it, applying nothing after. The drop half of
    /// <see cref="ResetSchemaAsync"/>, for a caller that wants the schema gone rather than fresh.
    /// </summary>
    public static async Task DropSchemaAsync(NpgsqlConnection connection, string schemaName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        SqlIdentifierSyntax.ValidateBareIdentifier(schemaName, nameof(schemaName));
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(ct);
        }

        await SchemaMigrations.DropSchemaAsync(connection, schemaName, DialectToken, ct);
    }
}

/// <summary>A server that speaks PostgreSQL's protocol, as its <c>version()</c> names it.</summary>
internal enum PostgresServer
{
    PostgreSql,
    CockroachDb,
    YugabyteDb,
}
