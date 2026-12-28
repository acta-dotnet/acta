using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Reflection;
using System.Text;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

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
    internal static readonly Assembly ProviderAssembly = typeof(PostgresSchemaMigrator).Assembly;

    internal static SqlResourceCatalog CreateCatalog(string? schema, string? table = null) =>
        new(ProviderAssembly, DialectToken, schema, table);

    private readonly int _retryAttempts = options.Advanced.DeadlockRetryAttempts;

    protected override Assembly DriverAssembly => typeof(NpgsqlConnection).Assembly;

    protected override int[] CertifiedMajors => [CertifiedDriverMajor];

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
                PostgresDialect.IsTransientConflictException(ex)
                || (server == PostgresServer.CockroachDb && CockroachSchemaLock.IsSchemaLockedConflict(ex)),
            retryAttempts,
            ct
        );

        if (server == PostgresServer.YugabyteDb && hosts.Length > 1)
        {
            var expectedMigration = applied.Count > 0 ? applied[^1] : shipped[^1].Name;
            var catalog = CreateCatalog(schema);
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
                        await new SchemaOperations(peerConn, catalog, commandTimeoutSeconds).ListAppliedMigrationsAsync(
                            transaction: null,
                            token
                        )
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
                PostgresDialect.IsTransientConflictException,
                retryAttempts,
                ct
            );
        }
        catch (PostgresException ex) when (PostgresDialect.IsTransientConflictException(ex))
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
        server switch
        {
            // CockroachDB commits an open transaction before each schema change while autocommit_before_ddl is on, which ends
            // the installer lock mid-install. With it off, a READ COMMITTED transaction answers DDL after any other statement
            // with "0A000: to use multi-statement transactions involving a schema change under weak isolation levels, enable
            // the autocommit_before_ddl setting" and turns SERIALIZABLE when DDL comes first, so the install runs SERIALIZABLE
            // there. SET LOCAL ends with the transaction, so a pooled session never carries it on, No Reset On Close or not.
            PostgresServer.CockroachDb => new(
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
                VerifyAfterCommit: true,
                CreateSchemaAsync: (transaction, schema, token) => CreateSchemaAsync(connection, transaction, schema, token)
            ),
            PostgresServer.PostgreSql => new(
                IsolationLevel.Unspecified,
                PrepareAsync: null,
                CommitAsStatement: true,
                CreateSchemaAsync: (transaction, schema, token) => CreateSchemaAsync(connection, transaction, schema, token),
                FinishAsync: (schema, token) => ApplyNativeSettingsAsync(connection, schema, token)
            ),
            _ => new(
                IsolationLevel.Unspecified,
                PrepareAsync: null,
                CommitAsStatement: true,
                CreateSchemaAsync: (transaction, schema, token) => CreateSchemaAsync(connection, transaction, schema, token)
            ),
        };

    /// <summary>
    /// Creates the schema when it is missing. CREATE SCHEMA IF NOT EXISTS asks for the CREATE right on the database even
    /// where the schema exists, which a role that installs into a schema a DBA made does not hold.
    /// </summary>
    private static async Task CreateSchemaAsync(NpgsqlConnection connection, DbTransaction transaction, string schema, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT to_regnamespace(@schema) IS NULL", connection, (NpgsqlTransaction)transaction)
        {
            CommandTimeout = SchemaMigrations.CommandTimeoutSeconds,
        };
        cmd.Parameters.Add(new NpgsqlParameter("schema", NpgsqlDbType.Text) { Value = schema });
        if (!(bool)(await cmd.ExecuteScalarAsync(ct))!)
        {
            return;
        }
        cmd.Parameters.Clear();
        cmd.CommandText = $"CREATE SCHEMA {schema}";
        await cmd.ExecuteNonQueryAsync(ct);
    }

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
    /// <see cref="ApplyToDatabaseAsync"/>. An existing database may have any name. A deploy step applies to a database
    /// infrastructure created.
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
                SqlIdentifierSyntax.ValidateDatabaseName(databaseName, nameof(databaseName));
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

    /// <summary>
    /// Applies native PostgreSQL heap reloptions (<c>fillfactor</c> and tighter autovacuum thresholds) on native
    /// PostgreSQL only, when migrations were actually applied, keeping the shared SQL init script free of <c>DO $$</c>
    /// blocks and PG-only reloptions that CockroachDB and YugabyteDB reject. Inspects <c>pg_class.reloptions</c> for
    /// plain heap tables (<c>relkind = 'r'</c>) so partitioned parents are skipped, already-tuned schemas take zero
    /// <c>ALTER TABLE</c> locks, and intentional DBA overrides (including <c>RESET</c>) are never overwritten on no-op starts.
    /// </summary>
    internal static async Task ApplyNativeStorageParametersAsync(NpgsqlConnection conn, string schema, CancellationToken ct)
    {
        SqlIdentifierSyntax.ValidateBareIdentifier(schema, nameof(schema));
        var current = await ReadTableRelOptionsAsync(conn, schema, ct);
        if (BuildNativeStorageParametersSql(schema, current) is not { } sql)
        {
            return;
        }

        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = SchemaMigrations.CommandTimeoutSeconds;
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Native PostgreSQL's storage parameters and routine settings, inside the install's transaction (Npgsql runs a
    /// command in the connection's open transaction): they commit with the migrations, under the installer lock.
    /// </summary>
    private static async Task ApplyNativeSettingsAsync(NpgsqlConnection conn, string schema, CancellationToken ct)
    {
        await ApplyNativeStorageParametersAsync(conn, schema, ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = SchemaMigrations.CommandTimeoutSeconds;
        cmd.CommandText = InstallSql.PostgresRoutineSettings(schema);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<Dictionary<string, HashSet<string>>> ReadTableRelOptionsAsync(
        NpgsqlConnection conn,
        string schema,
        CancellationToken ct
    )
    {
        const string ReadRelOptionsSql = """
            SELECT c.relname, array_to_string(c.reloptions, ',')
            FROM pg_catalog.pg_class c
            INNER JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = @schema AND c.relkind = 'r';
            """;

        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        await using var cmd = conn.CreateCommand();
        cmd.CommandTimeout = SchemaMigrations.CommandTimeoutSeconds;
        cmd.CommandText = ReadRelOptionsSql;
        cmd.Parameters.Add(new NpgsqlParameter<string>("@schema", schema));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var tableName = reader.GetString(0);
            var raw = reader.IsDBNull(1) ? null : reader.GetString(1);
            var set = new HashSet<string>(StringComparer.Ordinal);
            if (!string.IsNullOrEmpty(raw))
            {
                foreach (var entry in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    set.Add(entry);
                }
            }
            result[tableName] = set;
        }

        return result;
    }

    internal static string? BuildNativeStorageParametersSql(
        string schema,
        IReadOnlyDictionary<string, HashSet<string>>? currentRelOptions = null
    )
    {
        SqlIdentifierSyntax.ValidateBareIdentifier(schema, nameof(schema));
        var sb = new StringBuilder();
        foreach (var entity in ActaSchema.PostgresStorageTables)
        {
            var desired = new List<(string Key, string Assignment)>(3);
            if (entity.FillFactor > 0)
            {
                var fillFactor = entity.FillFactor.ToString(CultureInfo.InvariantCulture);
                desired.Add(("fillfactor", $"fillfactor = {fillFactor}"));
            }
            if (entity.AggressiveAutovacuum)
            {
                desired.Add(("autovacuum_vacuum_scale_factor", "autovacuum_vacuum_scale_factor = 0.02"));
                desired.Add(("autovacuum_vacuum_cost_limit", "autovacuum_vacuum_cost_limit = 2000"));
            }
            if (desired.Count == 0)
            {
                continue;
            }

            HashSet<string>? existingKeys = null;
            if (currentRelOptions is not null)
            {
                if (!currentRelOptions.TryGetValue(entity.TableName, out var existing))
                {
                    // Absent from plain heap tables (relkind = 'r'), e.g. a DBA-partitioned parent (relkind = 'p').
                    continue;
                }

                if (existing.Count > 0)
                {
                    existingKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var entry in existing)
                    {
                        var key = ExtractRelOptionKey(entry);
                        if (key.Length > 0)
                        {
                            existingKeys.Add(key);
                        }
                    }
                }
            }

            var missing = new List<string>(desired.Count);
            foreach (var (key, assignment) in desired)
            {
                if (existingKeys is null || !existingKeys.Contains(key))
                {
                    missing.Add(assignment);
                }
            }

            if (missing.Count == 0)
            {
                continue;
            }

            SqlIdentifierSyntax.ValidateBareIdentifier(entity.TableName, nameof(entity.TableName));
            sb.AppendLine(CultureInfo.InvariantCulture, $"ALTER TABLE {schema}.{entity.TableName} SET ({string.Join(", ", missing)});");
        }

        return sb.Length == 0 ? null : sb.ToString();
    }

    private static string ExtractRelOptionKey(string entry)
    {
        var eq = entry.IndexOf('=', StringComparison.Ordinal);
        return (eq >= 0 ? entry[..eq] : entry).Trim();
    }
}

/// <summary>A server that speaks PostgreSQL's protocol, as its <c>version()</c> names it.</summary>
internal enum PostgresServer
{
    PostgreSql,
    CockroachDb,
    YugabyteDb,
}
