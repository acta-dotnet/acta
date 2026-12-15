using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Acta.Tests.Conformance.Testing;
using Npgsql;

namespace Acta.Tests.Conformance.Postgres.Testing;

/// <summary>
/// PostgreSQL side of <see cref="IConformanceFixture"/>. Stateless dispatcher into
/// <see cref="PgIntegrationSchema"/>, catalog queries, and the public
/// test read factories.
/// </summary>
public sealed partial class PgConformanceFixture : IConformanceFixture
{
    /// <summary>
    /// The deadlock victims this process was answered, whoever caught them since. The errors themselves are kept, so each
    /// prints the statement and the whole way up to the test once its trace is complete.
    /// </summary>
    private static readonly ConcurrentDictionary<PostgresException, DateTime> DeadlockVictims = new(ReferenceEqualityComparer.Instance);

    /// <summary>A constructor, so the watch starts with the first fixture: a field's initializer alone waits for its first read.</summary>
    static PgConformanceFixture() =>
        AppDomain.CurrentDomain.FirstChanceException += (_, thrown) =>
        {
            if (
                thrown.Exception is PostgresException ex
                && (
                    ex.SqlState == PostgresErrorCodes.DeadlockDetected
                    || ex.MessageText.Contains("ABORT_REASON_PUSHER_ABORTED", StringComparison.Ordinal)
                )
            )
            {
                DeadlockVictims.TryAdd(ex, DateTime.UtcNow);
            }
        };

    /// <summary>
    /// A lock a NOWAIT probe could not take, or a timeout; never a deadlock, which the census counts instead. On
    /// CockroachDB and YugabyteDB also a restart (40001), which the DDL other specs run in parallel causes there by
    /// invalidating a transaction's catalog snapshot.
    /// </summary>
    public bool IsTransient(System.Data.Common.DbException exception) =>
        exception is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable }
        || exception is NpgsqlException { InnerException: TimeoutException }
        || (
            IntegrationConfig.PostgresServer != PgServer.PostgreSql
            && exception is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure }
        );

    /// <summary>A catalog read on a connection of its own, run again from its start after a transient failure.</summary>
    private async ValueTask<T> ReadCatalogAsync<T>(Func<NpgsqlConnection, Task<T>> read)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                await using var c = new NpgsqlConnection(IntegrationConfig.PostgresConnectionString!);
                await c.OpenAsync();
                return await read(c);
            }
            catch (NpgsqlException ex) when (IsTransient(ex) && waited.Elapsed < SpecWaits.Converge) { }
        }
    }

    /// <summary>
    /// The test database's deadlocks, read through <c>postgres</c> since the run starts before the test database exists
    /// (none yet reads as zero). A backend flushes its counters as it exits, so the pools are cleared and the read waits, up
    /// to ten seconds, until no client backend is connected to the test database. CockroachDB counts the cluster's
    /// deadlocks instead, and YugabyteDB answers null: its <c>pg_stat_database.deadlocks</c> stays at zero after a
    /// deadlock it broke.
    /// </summary>
    public async ValueTask<long?> ReadDeadlockCountAsync()
    {
        var test = new NpgsqlConnectionStringBuilder(IntegrationConfig.PostgresConnectionString);
        NpgsqlConnection.ClearAllPools();
        await using var conn = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(test.ConnectionString) { Database = "postgres" }.ConnectionString
        );
        await conn.OpenAsync();
        var server = await IntegrationConfig.ReadPostgresServerAsync(conn);
        if (server == PgServer.YugabyteDb)
        {
            return null;
        }

        if (server == PgServer.CockroachDb)
        {
            return await ReadCockroachDeadlockCountAsync(conn);
        }

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (
            DateTime.UtcNow < deadline
            && await ScalarAsync(
                conn,
                "SELECT count(*) FROM pg_stat_activity WHERE datname = @db AND backend_type = 'client backend'",
                test.Database!
            ) > 0
        )
        {
            await Task.Delay(100);
        }

        return await ScalarAsync(conn, "SELECT coalesce((SELECT deadlocks FROM pg_stat_database WHERE datname = @db), 0)", test.Database!);
    }

    /// <summary>
    /// The deadlocks every store of the cluster has broken. Each node records its stores' counts every ten seconds, so the
    /// read waits, up to <see cref="SpecWaits.Gate"/>, for a recording newer than itself.
    /// </summary>
    private static async Task<long> ReadCockroachDeadlockCountAsync(NpgsqlConnection conn)
    {
        await using var cmd = new NpgsqlCommand("SET allow_unsafe_internals = true", conn);
        await cmd.ExecuteNonQueryAsync();
        cmd.CommandText = "SELECT now()::TIMESTAMP";
        cmd.Parameters.AddWithValue("since", (DateTime)(await cmd.ExecuteScalarAsync())!);
        cmd.CommandText = "SELECT count(*) FROM crdb_internal.kv_node_status WHERE updated_at <= @since";
        var deadline = DateTime.UtcNow + SpecWaits.Gate;
        while (Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture) > 0)
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("A CockroachDB node recorded no status in time, so its deadlock count is stale.");
            }

            await Task.Delay(500);
        }

        // A metric reads as a decimal's text, 40 as 4E+1, which a cast to BIGINT does not parse.
        cmd.CommandText =
            "SELECT coalesce(sum((metrics->>'txnwaitqueue.deadlocks_total')::DECIMAL::BIGINT), 0) FROM crdb_internal.kv_store_status";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Neither server keeps a deadlock graph a query can read, so the victims the tests were answered are printed. PostgreSQL
    /// also logs each deadlock's processes and statements, which CI prints into the job summary; CockroachDB logs none, and
    /// it counts and replays on its own a deadlock of its internal transactions or of a statement outside a transaction.
    /// </summary>
    public ValueTask<IReadOnlyList<string>> ReadDeadlocksAsync(DateTime sinceUtc) =>
        ValueTask.FromResult<IReadOnlyList<string>>([
            IntegrationConfig.PostgresServer == PgServer.CockroachDb
                ? $"{DeadlockVictims.Count} victim(s) reached a test. CockroachDB logs no deadlock; one it replayed on its own reaches none."
                : "PostgreSQL logs each deadlock's processes and statements as 'deadlock detected' in the server log (CI: the job summary).",
            .. DeadlockVictims
                .OrderBy(victim => victim.Value)
                .Select(victim => $"{victim.Value:O} {victim.Key.BatchCommand?.CommandText}\n{victim.Key}"),
        ]);

    private static async Task<long> ScalarAsync(NpgsqlConnection conn, string sql, string database)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@db", database);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The user tables in <paramref name="schemaName"/> via the Postgres information_schema.
    /// </summary>
    public ValueTask<IReadOnlyList<string>> ListTablesAsync(string schemaName) =>
        ReadCatalogAsync<IReadOnlyList<string>>(async c =>
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText =
                "SELECT table_name FROM information_schema.tables WHERE table_schema = @s AND table_type = 'BASE TABLE' ORDER BY table_name;";
            cmd.Parameters.AddWithValue("@s", schemaName);
            var names = new List<string>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                names.Add(r.GetString(0));
            }

            return names;
        });

    public ValueTask<IReadOnlyList<(string Name, bool Nullable, int? MaxLength)>> ListColumnsAsync(string schemaName, string tableName) =>
        ReadCatalogAsync<IReadOnlyList<(string Name, bool Nullable, int? MaxLength)>>(async c =>
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText =
                "SELECT column_name, is_nullable, character_maximum_length FROM information_schema.columns WHERE table_schema = @s AND table_name = @t ORDER BY column_name;";
            cmd.Parameters.AddWithValue("@s", schemaName);
            cmd.Parameters.AddWithValue("@t", tableName);
            var cols = new List<(string, bool, int?)>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                cols.Add((r.GetString(0), r.GetString(1) == "YES", r.IsDBNull(2) ? null : r.GetInt32(2)));
            }

            return cols;
        });

    public ValueTask<IReadOnlyList<DbIndexInfo>> ListIndexesAsync(string schemaName, string tableName) =>
        ReadCatalogAsync<IReadOnlyList<DbIndexInfo>>(async c =>
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = """
                SELECT i.relname AS index_name, ix.indisunique AS is_unique, a.attname AS column_name, k.ord
                FROM pg_index ix
                JOIN pg_class i ON i.oid = ix.indexrelid
                JOIN pg_class t ON t.oid = ix.indrelid
                JOIN pg_namespace n ON n.oid = t.relnamespace
                JOIN LATERAL unnest(ix.indkey) WITH ORDINALITY AS k(attnum, ord) ON true
                JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum = k.attnum
                WHERE n.nspname = @s AND t.relname = @t AND k.ord <= ix.indnkeyatts
                ORDER BY i.relname, k.ord;
                """;
            cmd.Parameters.AddWithValue("@s", schemaName);
            cmd.Parameters.AddWithValue("@t", tableName);
            var dict = new Dictionary<string, (bool IsUnique, List<string> Columns)>(StringComparer.Ordinal);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                var name = r.GetString(0);
                var isUnique = r.GetBoolean(1);
                var col = r.GetString(2);
                if (!dict.TryGetValue(name, out var entry))
                {
                    dict[name] = entry = (isUnique, []);
                }
                entry.Columns.Add(col);
            }
            return dict.Select(kv => new DbIndexInfo(kv.Key, kv.Value.IsUnique, kv.Value.Columns)).ToList();
        });

    public ValueTask<IReadOnlyList<DbForeignKeyInfo>> ListForeignKeysAsync(string schemaName, string tableName) =>
        ReadCatalogAsync<IReadOnlyList<DbForeignKeyInfo>>(async c =>
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = """
                SELECT att.attname AS column_name, ref_t.relname AS target_table, ref_att.attname AS target_column, con.confdeltype::text AS on_delete
                FROM pg_constraint con
                JOIN pg_class t ON t.oid = con.conrelid
                JOIN pg_namespace n ON n.oid = t.relnamespace
                JOIN pg_class ref_t ON ref_t.oid = con.confrelid
                JOIN LATERAL unnest(con.conkey) WITH ORDINALITY AS lk(attnum, ord) ON true
                JOIN LATERAL unnest(con.confkey) WITH ORDINALITY AS fk(attnum, ord) ON fk.ord = lk.ord
                JOIN pg_attribute att ON att.attrelid = con.conrelid AND att.attnum = lk.attnum
                JOIN pg_attribute ref_att ON ref_att.attrelid = con.confrelid AND ref_att.attnum = fk.attnum
                WHERE con.contype = 'f' AND n.nspname = @s AND t.relname = @t
                ORDER BY con.conname, lk.ord;
                """;
            cmd.Parameters.AddWithValue("@s", schemaName);
            cmd.Parameters.AddWithValue("@t", tableName);
            var fks = new List<DbForeignKeyInfo>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                var onDelete = r.GetString(3) switch
                {
                    "c" => "cascade",
                    "n" => "set_null",
                    _ => "no_action",
                };
                fks.Add(new DbForeignKeyInfo(r.GetString(0), r.GetString(1), r.GetString(2), onDelete));
            }
            return fks;
        });

    public ValueTask<IReadOnlyList<DbCheckInfo>> ListCheckConstraintsAsync(string schemaName, string tableName) =>
        ReadCatalogAsync<IReadOnlyList<DbCheckInfo>>(async c =>
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = """
                SELECT con.conname AS check_name
                FROM pg_constraint con
                JOIN pg_class t ON t.oid = con.conrelid
                JOIN pg_namespace n ON n.oid = t.relnamespace
                WHERE con.contype = 'c' AND n.nspname = @s AND t.relname = @t AND con.conname LIKE 'ck\_%'
                ORDER BY con.conname;
                """;
            cmd.Parameters.AddWithValue("@s", schemaName);
            cmd.Parameters.AddWithValue("@t", tableName);
            var checks = new List<DbCheckInfo>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                checks.Add(new DbCheckInfo(r.GetString(0)));
            }
            return checks;
        });

    public ValueTask<IReadOnlyList<(string Column, string Collation)>> ListCollationOverridesAsync(string schemaName, string tableName) =>
        ReadCatalogAsync<IReadOnlyList<(string Column, string Collation)>>(async c =>
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText =
                "SELECT column_name, COALESCE(collation_name, udt_name) FROM information_schema.columns WHERE table_schema = @s AND table_name = @t AND (collation_name IS NOT NULL OR udt_name = 'citext') ORDER BY column_name;";
            cmd.Parameters.AddWithValue("@s", schemaName);
            cmd.Parameters.AddWithValue("@t", tableName);
            var overrides = new List<(string, string)>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                overrides.Add((r.GetString(0), r.GetString(1)));
            }

            return overrides;
        });

    public ValueTask<IIntegrationSchema> CreateSchemaAsync() => PgIntegrationSchema.CreateAsync();

    public ValueTask<int> CountTablesAsync(string schemaName) =>
        ReadCatalogAsync(async c =>
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = @s AND table_type = 'BASE TABLE';";
            cmd.Parameters.AddWithValue("@s", schemaName);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        });

    public void ApplyPeer(IActaBuilder builder, string name, string schemaName) =>
        builder.AddLedger(name, l => l.UsePostgres(HostConnectionString(), schemaName));

    private static string HostConnectionString()
    {
        var connString = IntegrationConfig.PostgresConnectionString
            ?? throw new InvalidOperationException("Postgres tests require ACTA_TEST_PG.");
        // A host's wait for a pooled connection is a guarded wait: every test starts at once on one pool.
        var sb = new NpgsqlConnectionStringBuilder(connString) { Timeout = (int)SpecWaits.Gate.TotalSeconds };
        if (string.IsNullOrWhiteSpace(sb.Database))
        {
            throw new InvalidOperationException(
                "Postgres test connection string must specify a Database. Otherwise the runtime "
                    + "registration store would connect to the default `postgres` DB and fail."
            );
        }

        return sb.ConnectionString;
    }

    public void ApplyProvider(IActaBuilder builder, string schemaName)
    {
        var connectionString = HostConnectionString();
        // Don't set SearchPath here - MSSQL has no analogue, and tests always qualify identifiers
        // with the schema. Quiet divergence trap if one provider auto-resolves unqualified names.

        // A test on PostgreSQL never retries a deadlock: the census fails the run on any, and the lock order is fixed
        // instead. CockroachDB and YugabyteDB keep the product's retry, since a conflict only a retry clears is part of
        // their normal running. A statement waits behind the suite's first wave as an open does, so the same gate bounds it.
        // On YugabyteDB the suite's fresh tables, which have no statistics yet, plan a rare command's reads (a retire, a
        // calendar publication) as ranges that the run's other writes keep restarting, so its retry is longer there.
        builder.UsePostgres(opts =>
        {
            opts.ConnectionString = connectionString;
            opts.Schema = schemaName;
            if (IntegrationConfig.PostgresServer == PgServer.PostgreSql)
            {
                opts.Advanced.DeadlockRetryAttempts = 1;
            }
            else if (IntegrationConfig.PostgresServer == PgServer.YugabyteDb)
            {
                opts.Advanced.DeadlockRetryAttempts = 20;
            }
            opts.Advanced.CommandTimeout = SpecWaits.Gate;
        });
    }

    public async ValueTask<string> EnsureBusinessProbeTableAsync(
        System.Data.Common.DbConnection connection,
        string schemaName,
        string tableName
    )
    {
        var qualified = $"{schemaName}.{tableName}";
        await TestDdl.RunAsync(() =>
            RetryDdlAsync(() =>
                ExecuteDdlAsync((NpgsqlConnection)connection, $"CREATE TABLE IF NOT EXISTS {qualified} (marker varchar(128) NOT NULL);")
            )
        );
        return qualified;
    }

    /// <summary>
    /// Runs <paramref name="ddl"/>, and on CockroachDB and YugabyteDB runs it again from its start while the server aborts
    /// it over a conflict, until <see cref="SpecWaits.Converge"/>: the fixture keeps the product's retry there, where DDL
    /// conflicts on the database's catalog. PostgreSQL runs it once, so the census sees every deadlock. The work must be
    /// whole again on a replay, since YugabyteDB commits each DDL statement on its own.
    /// </summary>
    internal static async Task RetryDdlAsync(Func<Task> ddl)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                await ddl();
                return;
            }
            catch (PostgresException ex)
                when (IntegrationConfig.PostgresServer != PgServer.PostgreSql
                    && new Acta.Postgres.PostgresDialect().IsTransientConflict(ex)
                    && waited.Elapsed < SpecWaits.Converge
                )
            {
                await Task.Delay(25);
            }
        }
    }

    /// <summary>Runs one batch of harness DDL on <paramref name="connection"/> under the provisioning command timeout.</summary>
    internal static async Task ExecuteDdlAsync(NpgsqlConnection connection, string sql, CancellationToken ct = default)
    {
        await using var cmd = new NpgsqlCommand(sql, connection) { CommandTimeout = SchemaMigrations.CommandTimeoutSeconds };
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
