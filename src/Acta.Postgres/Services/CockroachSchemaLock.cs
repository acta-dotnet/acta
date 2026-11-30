using System.Data;
using Npgsql;
using NpgsqlTypes;

namespace Acta.Postgres;

/// <summary>
/// Unlocks CockroachDB's default <c>schema_locked = true</c> table option on existing Acta tables before an atomic
/// migration transaction runs with <c>autocommit_before_ddl = off</c>, and restores <c>schema_locked = true</c>
/// afterward. Without this, CockroachDB refuses DDL against an existing locked table with SQLSTATE <c>57000</c>.
/// </summary>
internal static class CockroachSchemaLock
{
    private const int RelockTimeoutSeconds = 30;

    private static readonly string[] ActaTableNames = [.. ActaSchema.Entities.Select(static e => e.TableName), "migrations"];

    /// <summary>
    /// True for CockroachDB's <c>57000</c> rejection of DDL against a <c>schema_locked = true</c> table, which a retry
    /// cures when a concurrent installer re-locked a table between unlock and apply. CockroachDB places
    /// <c>schema_locked</c> in <c>Detail</c> and <c>is locked</c> in <c>MessageText</c>.
    /// </summary>
    internal static bool IsSchemaLockedConflict(Exception exception) =>
        exception is PostgresException { SqlState: PostgresErrorCodes.OperatorIntervention } pg
        && (
            (pg.Detail?.Contains("schema_locked", StringComparison.OrdinalIgnoreCase) ?? false)
            || pg.MessageText.Contains("schema_locked", StringComparison.OrdinalIgnoreCase)
            || pg.MessageText.Contains("is locked", StringComparison.OrdinalIgnoreCase)
        );

    /// <summary>
    /// Runs <paramref name="applyAsync"/> on CockroachDB, unlocking any existing locked Acta tables in
    /// <paramref name="schema"/> when migrations are pending and restoring <c>schema_locked = true</c> on every table
    /// unlocked here before returning.
    /// </summary>
    internal static async Task<IReadOnlyList<string>> RunWithUnlockedTablesAsync(
        string connectionString,
        NpgsqlConnection conn,
        string schema,
        IReadOnlyList<SchemaMigration> shipped,
        int retryAttempts,
        Func<Task<IReadOnlyList<string>>> applyAsync,
        CancellationToken ct
    )
    {
        if (!await HasPendingMigrationsAsync(conn, schema, shipped, ct))
        {
            return await applyAsync();
        }

        var lockedTables = await ListLockedTablesAsync(conn, schema, ActaTableNames, ct);
        if (lockedTables.Count == 0)
        {
            return await applyAsync();
        }

        return await RunWithUnlockedCoreAsync(connectionString, conn, schema, lockedTables, retryAttempts, applyAsync, ct);
    }

    /// <summary>
    /// Runs <paramref name="applyAsync"/> on CockroachDB, unlocking an existing locked outbox table when it is
    /// incomplete (such as missing an index after an interrupted install) and restoring <c>schema_locked = true</c>
    /// before returning.
    /// </summary>
    internal static async Task<bool> RunWithUnlockedOutboxTableAsync(
        string connectionString,
        NpgsqlConnection conn,
        string table,
        string? schema,
        int retryAttempts,
        Func<Task<bool>> applyAsync,
        CancellationToken ct
    )
    {
        var outbox = new SchemaOperations(
            conn,
            new SqlResourceCatalog(PostgresSchemaMigrator.DialectToken, schema, table),
            SchemaMigrations.CommandTimeoutSeconds
        );
        var state = await outbox.GetOutboxTableAsync(transaction: null, ct);
        if (!state.Exists || state.IsComplete)
        {
            return await applyAsync();
        }

        var resolvedSchema = schema
            ?? await PostgresSchemaMigrator.ResolveTableSchemaAsync(conn, OutboxIdentifier.Qualify(table, schema), ct);
        if (resolvedSchema is null || !SqlIdentifierSyntax.IsBareIdentifier(resolvedSchema))
        {
            return await applyAsync();
        }

        var lockedTables = await ListLockedTablesAsync(conn, resolvedSchema, [table], ct);
        if (lockedTables.Count == 0)
        {
            return await applyAsync();
        }

        return await RunWithUnlockedCoreAsync(connectionString, conn, resolvedSchema, lockedTables, retryAttempts, applyAsync, ct);
    }

    private static async Task<T> RunWithUnlockedCoreAsync<T>(
        string connectionString,
        NpgsqlConnection conn,
        string schema,
        List<string> lockedTables,
        int retryAttempts,
        Func<Task<T>> applyAsync,
        CancellationToken ct
    )
    {
        var unlocked = new List<string>(lockedTables.Count);
        Exception? applyError = null;
        try
        {
            foreach (var table in lockedTables)
            {
                // Record before executing so a lost response after server-side commit still gets re-locked in finally.
                unlocked.Add(table);
                try
                {
                    await SetSchemaLockedAsync(conn, schema, table, locked: false, retryAttempts, ct);
                }
                catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.InvalidSchemaName)
                {
                    unlocked.RemoveAt(unlocked.Count - 1);
                }
            }

            return await applyAsync();
        }
        catch (Exception ex)
        {
            applyError = ex;
            throw;
        }
        finally
        {
            if (unlocked.Count > 0)
            {
                await RestoreLocksAsync(connectionString, conn, schema, unlocked, retryAttempts, suppressErrors: applyError is not null);
            }
        }
    }

    internal static async Task<List<string>> ListLockedTablesAsync(
        NpgsqlConnection conn,
        string schema,
        string[] tableNames,
        CancellationToken ct
    )
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT c.relname
            FROM pg_class c
            INNER JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE
                n.nspname = @p_schema
                AND c.relkind = 'r'
                AND c.relname = ANY (@p_tables)
                AND 'schema_locked=true' = ANY (COALESCE(c.reloptions, ARRAY[]::TEXT[]))
            ORDER BY c.relname
            """,
            conn
        )
        {
            CommandTimeout = SchemaMigrations.CommandTimeoutSeconds,
        };
        cmd.Parameters.Add(new NpgsqlParameter("@p_schema", NpgsqlDbType.Text) { Value = schema });
        cmd.Parameters.Add(new NpgsqlParameter("@p_tables", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = tableNames });

        var locked = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            locked.Add(reader.GetString(0));
        }

        return locked;
    }

    internal static async Task SetSchemaLockedAsync(
        NpgsqlConnection conn,
        string schema,
        string table,
        bool locked,
        int retryAttempts,
        CancellationToken ct
    )
    {
        SqlIdentifierSyntax.ValidateBareIdentifier(schema, nameof(schema));
        SqlIdentifierSyntax.ValidateBareIdentifier(table, nameof(table));
        // Qualify with the current database so a concurrently dropped schema cannot resolve to a same-named database.
        var quotedDatabase = "\"" + conn.Database.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        var value = locked ? "true" : "false";

        await DeadlockRetry.RunAsync(
            async token =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandTimeout = locked ? RelockTimeoutSeconds : SchemaMigrations.CommandTimeoutSeconds;
                // ALTER TABLE takes no parameters for identifiers; schema and table pass ValidateBareIdentifier and
                // database is double-quote escaped.
                cmd.CommandText = $"ALTER TABLE {quotedDatabase}.{schema}.{table} SET (schema_locked = {value})";
                await cmd.ExecuteNonQueryAsync(token);
                return 0;
            },
            new PostgresDialect().IsTransientConflict,
            retryAttempts,
            ct
        );
    }

    private static async Task<bool> HasPendingMigrationsAsync(
        NpgsqlConnection conn,
        string schema,
        IReadOnlyList<SchemaMigration> shipped,
        CancellationToken ct
    )
    {
        IReadOnlySet<string> applied;
        try
        {
            applied = (
                await new SchemaOperations(
                    conn,
                    new SqlResourceCatalog(PostgresSchemaMigrator.DialectToken, schema),
                    SchemaMigrations.CommandTimeoutSeconds
                ).ListAppliedMigrationsAsync(transaction: null, ct)
            ).Names;
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.InvalidSchemaName)
        {
            return true;
        }

        try
        {
            SchemaMigrations.RefuseForeignBaseline(shipped, applied, PostgresSchemaMigrator.DialectToken);
        }
        catch (InvalidOperationException)
        {
            // Let ApplyAsync report the foreign baseline without touching schema_locked on foreign tables.
            return false;
        }

        return shipped.Any(m => !applied.Contains(m.Name));
    }

    private static async Task RestoreLocksAsync(
        string connectionString,
        NpgsqlConnection existingConn,
        string schema,
        List<string> unlocked,
        int retryAttempts,
        bool suppressErrors
    )
    {
        using var relockCts = new CancellationTokenSource(TimeSpan.FromSeconds(RelockTimeoutSeconds));
        var ct = relockCts.Token;

        var failures = new List<Exception>();
        await using var fallback = new NpgsqlConnection(connectionString);
        foreach (var table in unlocked)
        {
            try
            {
                if (existingConn.State == ConnectionState.Open)
                {
                    try
                    {
                        await SetSchemaLockedAsync(existingConn, schema, table, locked: true, retryAttempts, ct);
                        continue;
                    }
                    catch (NpgsqlException) when (existingConn.State != ConnectionState.Open)
                    {
                        // Retry this table on a fresh connection when existingConn dropped mid-relock.
                    }
                }

                if (fallback.State != ConnectionState.Open)
                {
                    await fallback.OpenAsync(ct);
                }

                await SetSchemaLockedAsync(fallback, schema, table, locked: true, retryAttempts, ct);
            }
            catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.InvalidSchemaName)
            {
                // Table was dropped concurrently; nothing left to re-lock.
            }
            catch (NpgsqlException ex)
            {
                failures.Add(ex);
                if (fallback.State != ConnectionState.Open && existingConn.State != ConnectionState.Open)
                {
                    break;
                }
            }
            catch (OperationCanceledException ex)
            {
                failures.Add(ex);
                break;
            }
        }

        if (failures.Count > 0 && !suppressErrors)
        {
            throw new InvalidOperationException(
                $"Applied schema changes in schema '{schema}' on CockroachDB, but failed to restore schema_locked = true on all unlocked tables.",
                failures[0]
            );
        }
    }
}
