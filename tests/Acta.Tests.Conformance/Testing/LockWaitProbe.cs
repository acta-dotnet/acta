using System.Data.Common;

namespace Acta.Tests.Conformance.Testing;

/// <summary>The lock a session is blocked on: an application lock (a namespace's schedule lock, a table's outbox lock), or a row.</summary>
internal enum LockWait
{
    ApplicationLock,
    Row,
}

/// <summary>
/// Orders a concurrency spec's transactions on a wait the server itself reports, read from its session views, rather
/// than on elapsed time, which a slow connection open or a cold first call can pass for a wait. Server providers only.
/// </summary>
internal static class LockWaitProbe
{
    /// <summary>
    /// Returns once a session running the statement that contains <paramref name="sqlFragment"/> is blocked on a lock of
    /// the given kind. Fails when <paramref name="operation"/> completes first, since it then never waited, and when no
    /// such wait shows within <see cref="SpecWaits.Gate"/>.
    /// </summary>
    public static Task WaitAsync(IDbSession db, string sqlFragment, LockWait kind, Task operation, CancellationToken ct) =>
        WaitAsync(db, sqlFragment, kind, operation, blocker: null, ct);

    /// <summary>
    /// Counts only a wait on a lock <paramref name="blocker"/>'s session holds, so a statement whose text other specs'
    /// sessions also run is told apart from theirs.
    /// </summary>
    public static Task WaitAsync(
        IDbSession db,
        string sqlFragment,
        LockWait kind,
        Task operation,
        DbTransaction? blocker,
        CancellationToken ct
    ) => WaitForSessionsAsync(db, sqlFragment, kind, sessions: 1, operation, blocker, ct);

    /// <summary>
    /// Returns once <paramref name="sessions"/> sessions wait so, for a spec that races several on one lock. It names no
    /// blocker, because SQL Server reports a session queued behind another waiter as blocked by that waiter.
    /// </summary>
    public static Task WaitAsync(IDbSession db, string sqlFragment, LockWait kind, int sessions, Task operation, CancellationToken ct) =>
        WaitForSessionsAsync(db, sqlFragment, kind, sessions, operation, blocker: null, ct);

    private static async Task WaitForSessionsAsync(
        IDbSession db,
        string sqlFragment,
        LockWait kind,
        int sessions,
        Task operation,
        DbTransaction? blocker,
        CancellationToken ct
    )
    {
        var isYugabyte = db.Provider == DbProvider.Postgres && IntegrationConfig.PostgresServer == PgServer.YugabyteDb;
        int? blockerSession = blocker is null || isYugabyte ? null : await SessionIdAsync(db.Provider, blocker, ct);
        string? blockerXid = blocker is null || !isYugabyte ? null : await YugabyteTransactionIdAsync(blocker, ct);
        var connections = await OpenProbeConnectionsAsync(db, isYugabyte, ct);
        try
        {
            var deadline = DateTime.UtcNow + SpecWaits.Gate;
            DbException? restarted = null;
            while (DateTime.UtcNow < deadline)
            {
                if (operation.IsCompleted)
                {
                    await operation;
                    throw new InvalidOperationException(
                        $"The operation running '{sqlFragment}' finished without waiting on a {kind} lock."
                    );
                }

                long waiting = 0;
                try
                {
                    foreach (var connection in connections)
                    {
                        waiting += await CountWaitersAsync(
                            db.Provider,
                            db.Schema,
                            connection,
                            sqlFragment,
                            kind,
                            blockerSession,
                            blockerXid,
                            ct
                        );
                    }
                }
                // On YugabyteDB the DDL other specs run in parallel restarts a catalog read (40001); the next poll reads again.
                catch (DbException ex) when (db.Dialect.IsTransientConflict(ex))
                {
                    restarted = ex;
                    waiting = 0;
                }

                if (waiting >= sessions)
                {
                    return;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(20), ct);
            }

            var detail = isYugabyte ? await DescribeYugabyteWaitAsync(connections, sqlFragment, blockerXid, operation, ct) : "";
            throw new TimeoutException(
                $"Fewer than {sessions} sessions running '{sqlFragment}' waited on a {kind} lock within {SpecWaits.Gate.TotalSeconds:0} s.{detail}",
                restarted
            );
        }
        finally
        {
            foreach (var connection in connections)
            {
                await connection.DisposeAsync();
            }
        }
    }

    private static async Task<int> SessionIdAsync(DbProvider provider, DbTransaction transaction, CancellationToken ct)
    {
        await using var cmd = transaction.Connection!.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = provider == DbProvider.SqlServer ? "SELECT CAST(@@SPID AS INT)" : "SELECT pg_backend_pid()";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<string> YugabyteTransactionIdAsync(DbTransaction transaction, CancellationToken ct)
    {
        await using var cmd = transaction.Connection!.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT b.yb_backend_xid::text FROM pg_stat_activity b WHERE b.pid = pg_backend_pid()";
        var xid = Convert.ToString(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
        if (string.IsNullOrEmpty(xid))
        {
            throw new InvalidOperationException("Blocker transaction has no YugabyteDB transaction id.");
        }

        return xid;
    }

    private static async Task<List<DbConnection>> OpenProbeConnectionsAsync(IDbSession db, bool isYugabyte, CancellationToken ct)
    {
        var first = await db.OpenConnectionAsync(ct);
        if (!isYugabyte || IntegrationConfig.PostgresConnectionString is not { } rawConnectionString)
        {
            return [first];
        }

        DbProviderFactory? factory;
        DbConnectionStringBuilder? builder;
        string database;
        string[] hosts;
        try
        {
            factory = DbProviderFactories.GetFactory(first);
            builder = factory?.CreateConnectionStringBuilder();
            if (factory is null || builder is null)
            {
                return [first];
            }

            builder.ConnectionString = rawConnectionString;
            if (!builder.TryGetValue("Host", out var rawHost))
            {
                return [first];
            }

            hosts = Convert
                .ToString(rawHost, System.Globalization.CultureInfo.InvariantCulture)!
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (hosts.Length <= 1)
            {
                return [first];
            }

            database = first.Database;
        }
        catch
        {
            await first.DisposeAsync();
            throw;
        }

        await first.DisposeAsync();

        builder["Database"] = database;
        // Per-host probe pools open right after SchemasUpFront creates hundreds of tables; skip backend type loading
        // (probe queries use built-in catalog views and text parameters only) and match the fixture's guarded open timeout.
        builder["Timeout"] = (int)SpecWaits.Gate.TotalSeconds;
        builder["Server Compatibility Mode"] = "NoTypeLoading";
        builder.Remove("Load Balance Hosts");
        builder.Remove("Target Session Attributes");

        var opened = new List<DbConnection>(hosts.Length);
        try
        {
            foreach (var host in hosts)
            {
                var nodeBuilder = factory.CreateConnectionStringBuilder()!;
                nodeBuilder.ConnectionString = builder.ConnectionString;
                nodeBuilder["Host"] = host;

                var conn = factory.CreateConnection()
                    ?? throw new InvalidOperationException("The database provider factory returned no connection.");
                opened.Add(conn);
                conn.ConnectionString = nodeBuilder.ConnectionString;
                await conn.OpenAsync(ct);
            }

            return opened;
        }
        catch
        {
            foreach (var conn in opened)
            {
                await conn.DisposeAsync();
            }

            throw;
        }
    }

    private static async Task<long> CountWaitersAsync(
        DbProvider provider,
        string schema,
        DbConnection connection,
        string sqlFragment,
        LockWait kind,
        int? blockerSession,
        string? blockerXid,
        CancellationToken ct
    )
    {
        if (provider == DbProvider.SqlServer && blockerSession is { } holder)
        {
            return await CountSqlServerWaitersBehindAsync(connection, sqlFragment, kind, holder, ct);
        }

        await using var cmd = connection.CreateCommand();
        if (provider == DbProvider.SqlServer)
        {
            // sp_getapplock waits on an APPLICATION resource, a row lock on a KEY, which under optimized locking follows
            // the XACT that holds the row. A waiting request's own text is then the lock procedure, so the batch is read
            // from the session's input buffer.
            cmd.CommandText =
                "SELECT COUNT_BIG(*) FROM sys.dm_exec_requests r CROSS APPLY sys.dm_exec_input_buffer(r.session_id, r.request_id) b "
                + "WHERE r.session_id <> @@SPID AND r.wait_type LIKE 'LCK%' AND r.wait_resource LIKE @p_resource AND b.event_info LIKE @p_sql";
            AddParameter(cmd, "@p_resource", SqlServerResource(kind));
        }
        else if (IntegrationConfig.PostgresServer == PgServer.CockroachDb)
        {
            // CockroachDB leaves pg_stat_activity empty. A waiter is a lock-table entry not granted to a running query's
            // transaction, its blocker the entry granted on the same key, and an advisory lock a key of system.advisory_locks.
            // Row waits are scoped to this database and schema so parallel OwnSchema specs cannot match each other.
            cmd.CommandText =
                "SELECT count(DISTINCT q.session_id) FROM crdb_internal.cluster_queries q "
                + "JOIN crdb_internal.cluster_locks w ON w.txn_id = q.txn_id AND NOT w.granted "
                + (
                    blockerSession is null
                        ? ""
                        : "JOIN crdb_internal.cluster_locks h ON h.lock_key = w.lock_key AND h.granted "
                            + "JOIN crdb_internal.cluster_sessions s ON s.kv_txn = h.txn_id::STRING AND s.pg_backend_pid = @p_blocker "
                )
                + "WHERE q.database = current_database() AND q.query LIKE @p_sql AND "
                + (
                    kind == LockWait.ApplicationLock
                        ? "(w.database_name = 'system' AND w.table_name = 'advisory_locks')"
                        : "w.database_name = current_database() AND w.schema_name = @p_schema"
                );
            if (kind != LockWait.ApplicationLock)
            {
                AddParameter(cmd, "@p_schema", schema);
            }
        }
        else if (IntegrationConfig.PostgresServer == PgServer.YugabyteDb)
        {
            // YugabyteDB reports every lock wait as an RPC wait and leaves pg_blocking_pids empty. pg_locks names a waiting
            // transaction and the transactions blocking it, and pg_stat_activity names each session's transaction. Because
            // pg_stat_activity is node-local, on a multi-host cluster OpenProbeConnectionsAsync polls every host using the
            // blocker's cluster-wide transaction id. By default pg_locks leaves out a transaction younger than a second and
            // lists at most 16, which hides a waiter behind busier neighbours.
            cmd.CommandText =
                "SET yb_locks_min_txn_age = 0; SET yb_locks_max_transactions = 2147483647; "
                + "SELECT count(DISTINCT a.pid) FROM pg_stat_activity a "
                + "JOIN pg_locks l ON NOT l.granted AND l.ybdetails->>'transactionid' = a.yb_backend_xid::text "
                + "WHERE a.datname = current_database() AND a.pid <> pg_backend_pid() AND a.query LIKE @p_sql AND "
                + (kind == LockWait.ApplicationLock ? "l.locktype = 'advisory'" : "l.locktype <> 'advisory'")
                + (blockerXid is null ? "" : " AND l.ybdetails->'blocked_by' ? @p_blocker_xid");
        }
        else
        {
            // An advisory lock waits as 'advisory', a row lock on the holder's transaction id or the tuple. The view keeps the
            // first 1 kB of a statement's text, so a fragment comes from its first lines.
            cmd.CommandText =
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() "
                + "AND wait_event_type = 'Lock' AND query LIKE @p_sql AND "
                + (kind == LockWait.ApplicationLock ? "wait_event = 'advisory'" : "wait_event IN ('transactionid', 'tuple')")
                + (blockerSession is null ? "" : " AND @p_blocker = ANY(pg_blocking_pids(pid))");
        }

        AddParameter(cmd, "@p_sql", $"%{sqlFragment}%");
        if (blockerSession is { } session)
        {
            AddParameter(cmd, "@p_blocker", session);
        }
        if (blockerXid is not null)
        {
            AddParameter(cmd, "@p_blocker_xid", blockerXid);
        }

        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string SqlServerResource(LockWait kind) => kind == LockWait.ApplicationLock ? "APPLICATION%" : "%KEY: %";

    /// <summary>
    /// Counts the sessions that run the fragment and wait on a lock <paramref name="holder"/> holds, at once or behind
    /// other waiters. SQL Server names as a waiter's blocker the session ahead of it in the lock's queue, and under
    /// optimized locking every wait on a row of one transaction queues on that transaction's one XACT lock, so another
    /// spec's read of the shared schema can stand between the waiter and the holder.
    /// </summary>
    private static async Task<long> CountSqlServerWaitersBehindAsync(
        DbConnection connection,
        string sqlFragment,
        LockWait kind,
        int holder,
        CancellationToken ct
    )
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT r.session_id, r.blocking_session_id, "
            + "CASE WHEN r.wait_type LIKE 'LCK%' AND r.wait_resource LIKE @p_resource AND b.event_info LIKE @p_sql THEN 1 ELSE 0 END "
            + "FROM sys.dm_exec_requests r OUTER APPLY sys.dm_exec_input_buffer(r.session_id, r.request_id) b "
            + "WHERE r.session_id <> @@SPID AND r.blocking_session_id > 0";
        AddParameter(cmd, "@p_resource", SqlServerResource(kind));
        AddParameter(cmd, "@p_sql", $"%{sqlFragment}%");

        var aheadOf = new Dictionary<int, int>();
        var running = new List<int>();
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var session = Convert.ToInt32(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture);
                aheadOf[session] = Convert.ToInt32(reader.GetValue(1), System.Globalization.CultureInfo.InvariantCulture);
                if (Convert.ToInt32(reader.GetValue(2), System.Globalization.CultureInfo.InvariantCulture) == 1)
                {
                    running.Add(session);
                }
            }
        }

        long waiting = 0;
        foreach (var waiter in running)
        {
            var session = waiter;
            // A queue holds each session once, so the walk ends within their count, also on the cycle a deadlock leaves.
            for (var hops = 0; hops < aheadOf.Count && aheadOf.TryGetValue(session, out var ahead); hops++)
            {
                if (ahead == holder)
                {
                    waiting++;
                    break;
                }

                session = ahead;
            }
        }

        return waiting;
    }

    private static async Task<string> DescribeYugabyteWaitAsync(
        List<DbConnection> connections,
        string sqlFragment,
        string? blockerXid,
        Task operation,
        CancellationToken ct
    )
    {
        var lines = new List<string> { $" opStatus={operation.Status} blockerXid={blockerXid ?? "<null>"}" };
        var loggedBlockers = false;
        for (var i = 0; i < connections.Count; i++)
        {
            var conn = connections[i];
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    "SET yb_locks_min_txn_age = 0; SET yb_locks_max_transactions = 2147483647; "
                    + "SELECT a.pid, a.state, COALESCE(a.wait_event_type, ''), COALESCE(a.wait_event, ''), "
                    + "COALESCE(a.yb_backend_xid::text, ''), left(a.query, 100), "
                    + "COALESCE((SELECT string_agg(l.locktype || ':' || l.granted::text || ':' || COALESCE(l.ybdetails->>'blocked_by', ''), '; ') "
                    + "FROM pg_locks l WHERE l.ybdetails->>'transactionid' = a.yb_backend_xid::text), '') "
                    + "FROM pg_stat_activity a WHERE a.datname = current_database() AND a.pid <> pg_backend_pid() AND a.query LIKE @p_sql";
                AddParameter(cmd, "@p_sql", $"%{sqlFragment}%");
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    lines.Add(
                        $" node[{i}] pid={reader.GetValue(0)} state={reader.GetValue(1)} wait={reader.GetValue(2)}/{reader.GetValue(3)} "
                            + $"xid={reader.GetValue(4)} locks=[{reader.GetValue(6)}] q={reader.GetValue(5)}"
                    );
                }
            }
            catch (Exception ex)
            {
                lines.Add($" node[{i}] diag-error={ex.Message}");
            }

            if (!loggedBlockers && blockerXid is not null)
            {
                try
                {
                    await using var lockCmd = conn.CreateCommand();
                    lockCmd.CommandText =
                        "SET yb_locks_min_txn_age = 0; SET yb_locks_max_transactions = 2147483647; "
                        + "SELECT COALESCE(string_agg(COALESCE(l.locktype, '') || ':' || COALESCE(l.ybdetails->>'transactionid', ''), '; '), '') "
                        + "FROM pg_locks l WHERE NOT l.granted AND l.ybdetails->'blocked_by' ? @p_blocker_xid";
                    AddParameter(lockCmd, "@p_blocker_xid", blockerXid);
                    var blocked = Convert.ToString(await lockCmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
                    lines.Add($" blockerWaiters=[{blocked}]");
                    loggedBlockers = true;
                }
                catch (Exception ex)
                {
                    lines.Add($" node[{i}] blocker-diag-error={ex.Message}");
                }
            }
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static void AddParameter(DbCommand cmd, string name, object value)
    {
        var parameter = cmd.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        cmd.Parameters.Add(parameter);
    }
}
