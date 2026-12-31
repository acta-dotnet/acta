using System.Data.Common;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Acta;

/// <summary>
/// Provider-backed execute surface. Owns connection open, deadlock retry, routine-vs-inline dispatch,
/// provider-owned write transactions, and primary-result-set selection so handlers stay provider-free.
/// </summary>
internal sealed partial class DbSession : IDbSession, IAsyncDisposable, IDisposable
{
    private readonly string _connectionString;
    private readonly ISqlDialect _dialect;
    private readonly SqlResourceCatalog _sql;
    private readonly int _commandTimeoutSeconds;
    private readonly int _retryAttempts;
    private readonly ActaLog.NonThrowingLogger _log;
    private readonly LedgerRegistry? _ledgers;

    /// <summary>The check a peer ledger's session makes on its first connection; null on a host's own ledger.</summary>
    private readonly PeerLedgerCheck? _peer;

    /// <summary>One once <see cref="_peer"/> has passed.</summary>
    private int _peerChecked;

    /// <summary>True in the call that is making the peer check, whose own read of the ledger opens a connection too.</summary>
    private readonly AsyncLocal<bool> _checkingPeer = new();

    /// <summary>The queue this session's owned writes wait their turn on (<see cref="ISqlDialect.OwnedWriteQueue"/>), or null.</summary>
    private readonly SemaphoreSlim? _writeQueue;

    /// <summary>The persistent writer slot lease when the dialect keeps one long-lived writer, or null.</summary>
    private readonly IOwnedWriteSession? _ownedWriter;

    /// <summary>One once <see cref="ISqlDialect.VerifyOwnedConnectionAsync"/> has accepted this session's server.</summary>
    private int _connectionVerified;

    public DbSession(
        SqlProviderOptions options,
        ISqlDialect dialect,
        SqlResourceCatalog sql,
        ILogger<DbSession>? log = null,
        LedgerRegistry? ledgers = null,
        PeerLedgerCheck? peer = null
    )
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.ConnectionString);
        ArgumentNullException.ThrowIfNull(dialect);
        ArgumentNullException.ThrowIfNull(sql);
        SqlIdentifierSyntax.ValidateBareIdentifier(options.Schema, nameof(options.Schema));

        Provider = dialect.Provider;
        Schema = options.Schema;
        _connectionString = options.ConnectionString;
        _dialect = dialect;
        _sql = sql;
        _commandTimeoutSeconds = (int)Math.Ceiling(options.Advanced.CommandTimeout.TotalSeconds);
        _retryAttempts = Math.Max(1, options.Advanced.DeadlockRetryAttempts);
        _log = new ActaLog.NonThrowingLogger(log ?? NullLogger<DbSession>.Instance);
        _writeQueue = dialect.OwnedWriteQueue(options.ConnectionString);
        _ownedWriter = dialect.AcquireOwnedWriteSession(options.ConnectionString);
        _ledgers = ledgers;
        _peer = peer;
    }

    public DbProvider Provider { get; }

    public ISqlDialect Dialect => _dialect;

    public string Schema { get; }

    /// <summary>
    /// A handler reads this before a peer's first connection has loaded its ledger: until then a peer is addressed by the
    /// name its host registered it under, which the check that follows proves the ledger answers to.
    /// </summary>
    public string? LedgerName => _ledgers?.Current?.Ledger?.LedgerName ?? _peer?.Name;

    public async Task<DbConnection> OpenConnectionAsync(CancellationToken ct)
    {
        await EnsureAmbientAndPeerCheckedAsync(ct);

        var connection = _dialect.CreateConnection(_connectionString);
        try
        {
            await connection.OpenAsync(ct);
            if (Volatile.Read(ref _connectionVerified) == 0)
            {
                await _dialect.VerifyOwnedConnectionAsync(connection, ct);
                Volatile.Write(ref _connectionVerified, 1);
            }

            return connection;
        }
        catch
        {
            await DisposeFailedAttemptAsync(null, connection, persistentWriter: false, null);
            throw;
        }
    }

    public Task<T> QueryAsync<T>(
        string stem,
        Action<DbCommand> bind,
        Func<DbDataReader, CancellationToken, Task<T>> read,
        CancellationToken ct
    ) =>
        Run(
            async token =>
            {
                await using var conn = await OpenConnectionAsync(token);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = _sql.Load(stem);
                cmd.CommandTimeout = _commandTimeoutSeconds;
                bind(cmd);
                _dialect.PrepareInlineCommand(cmd);
                await using var reader = await cmd.ExecuteReaderAsync(token);
                return await read(reader, token);
            },
            ct
        );

    public Task<IReadOnlyList<T>> ExecuteAsync<T>(
        StoreCommand command,
        Action<DbCommand> bind,
        Func<DbDataReader, T> mapRow,
        CancellationToken ct
    ) =>
        ExecuteThenCommitAsync(
            command,
            bind,
            (cmd, kind, statements, token) =>
                ReadPrimaryRowsAsync(cmd, mapRow, kind, command.ReturnsPayload, command.AppendResultSets, statements, token),
            ct
        );

    public async Task<T?> ExecuteSingleAsync<T>(
        StoreCommand command,
        Action<DbCommand> bind,
        Func<DbDataReader, T> mapRow,
        CancellationToken ct
    )
        where T : class
    {
        var rows = await ExecuteThenCommitAsync(
            command,
            bind,
            (cmd, kind, statements, token) =>
                ReadPrimaryRowsAsync(cmd, mapRow, kind, command.ReturnsPayload, command.AppendResultSets, statements, token),
            ct
        );
        return rows.Count > 0 ? rows[^1] : null;
    }

    public async Task<DbTransaction> BeginStepTransactionAsync(CancellationToken ct)
    {
        await EnsureAmbientAndPeerCheckedAsync(ct);
        var connection = _dialect.CreateCallerConnection(_connectionString);
        try
        {
            await connection.OpenAsync(ct);
            return await connection.BeginTransactionAsync(ct);
        }
        catch
        {
            try
            {
                await connection.DisposeAsync();
            }
            catch (Exception cleanup)
            {
                ActaLog.ConnectionDisposeFailed(_log, cleanup);
            }
            throw;
        }
    }

    public Task CommitStepTransactionAsync(DbTransaction transaction) => transaction.CommitAsync(CancellationToken.None);

    /// <summary>
    /// Caller-transaction execute: joins the supplied transaction rather than owning one. No connection
    /// open/dispose, no BeginOwnedWriteTransaction, no commit/rollback, and no DeadlockRetry - Acta never
    /// retries inside the caller's transaction; any failure requires the caller to roll it back.
    /// </summary>
    public Task<IReadOnlyList<T>> ExecuteInTransactionAsync<T>(
        DbTransaction transaction,
        StoreCommand command,
        Action<DbCommand> bind,
        Func<DbDataReader, T> mapRow,
        CancellationToken ct
    )
    {
        var kind = _sql.Resolve(command);
        var connection = ValidateCallerTransaction(transaction);
        _dialect.PrepareCallerConnection(connection);
        var statements = LoadSplitStatements(connection, command, kind);
        // Single attempt (Acta never retries inside the caller's transaction) but through the same
        // IsCancellation funnel the owned paths use: a token-cancelled provider command (SqlClient surfaces
        // it as SqlException 3980/0, not OperationCanceledException) is translated here too.
        return UnwrapClientFailureAsync(() =>
            DeadlockRetry.RunAsync(
                async token =>
                {
                    var cmd = CreateBoundWriteCommand(connection, transaction, command, kind, bind);
                    return await UseWriteResourceAsync(cmd, c =>
                        ReadPrimaryRowsAsync(c, mapRow, kind, command.ReturnsPayload, command.AppendResultSets, statements, token)
                    );
                },
                static _ => false,
                maxAttempts: 1,
                ct,
                _dialect.IsCancellation
            )
        );
    }

    public Task ExecuteAsync(StoreCommand command, Action<DbCommand> bind, CancellationToken ct) =>
        ExecuteThenCommitAsync<object?>(
            command,
            bind,
            async (cmd, _, statements, token) =>
            {
                if (statements is { Count: > 1 })
                {
                    foreach (var statement in statements)
                    {
                        cmd.CommandText = statement;
                        await cmd.ExecuteNonQueryAsync(token);
                    }
                }
                else
                {
                    await cmd.ExecuteNonQueryAsync(token);
                }

                return null;
            },
            ct
        );

    /// <summary>Runs one owned write, behind the write queue when the session has one.</summary>
    private async Task<T> ExecuteThenCommitAsync<T>(
        StoreCommand command,
        Action<DbCommand> bind,
        Func<DbCommand, StoreExecutionKind, IReadOnlyList<string>?, CancellationToken, Task<T>> execute,
        CancellationToken ct
    )
    {
        if (_writeQueue is null)
        {
            return await ExecuteThenCommitCoreAsync(command, bind, execute, ct);
        }

        await _writeQueue.WaitAsync(ct);
        try
        {
            if (_ownedWriter is null)
            {
                return await ExecuteThenCommitCoreAsync(command, bind, execute, ct);
            }

            await _ownedWriter.EnterWriteAsync(ct);
            try
            {
                return await ExecuteThenCommitCoreAsync(command, bind, execute, ct);
            }
            finally
            {
                _ownedWriter.ExitWrite();
            }
        }
        finally
        {
            _writeQueue.Release();
        }
    }

    /// <summary>
    /// Retries database-aborted attempts after cleanup. SQLite keeps its transaction open until
    /// reading succeeds, then commits outside retry. Server calls commit inside the command, and a statement
    /// batch's transaction block, where the dialect opens one, commits inside the retry as that command would.
    /// Binding, mapping, and resource-disposal failures are excluded from conflict classification.
    /// </summary>
    private async Task<T> ExecuteThenCommitCoreAsync<T>(
        StoreCommand command,
        Action<DbCommand> bind,
        Func<DbCommand, StoreExecutionKind, IReadOnlyList<string>?, CancellationToken, Task<T>> execute,
        CancellationToken ct
    )
    {
        var kind = _sql.Resolve(command);
        IReadOnlyList<string>? cachedStatements = null;
        var persistentWriter = _ownedWriter is not null;
        var executed = await Run(
            async token =>
            {
                var conn = await OpenWriteConnectionAsync(token);
                DbTransaction? tx = null;
                try
                {
                    tx = _dialect.BeginOwnedWriteTransaction(conn);
                    var statements = cachedStatements ??= LoadSplitStatements(conn, command, kind);
                    var multiStatement = statements is { Count: > 1 };
                    var block =
                        tx is null && kind == StoreExecutionKind.Inline ? _dialect.BeginInlineWriteTransaction(conn, multiStatement) : null;
                    tx ??= block;
                    var (cmd, cachedCmd) = CreateOwnedWriteCommand(conn, tx, command, kind, bind);
                    var value = await UseOwnedWriteCommandAsync(cmd, cachedCmd, c =>
                        execute(c, kind, multiStatement ? statements : null, token)
                    );
                    if (block is not null)
                    {
                        // A conflict at this commit aborted the batch, so the batch runs again. A lost connection is
                        // no conflict: whether the commit landed is unknown, and it is never replayed.
                        await block.CommitAsync(token);
                    }

                    return new ExecutedBatch<T>(conn, tx, Committed: block is not null, value);
                }
                catch (Exception ex)
                {
                    // Roll the failed attempt back here rather than leaning on a scope exit: the
                    // connection and transaction outlive this lambda on the success path, so only the
                    // throwing path may dispose them, and it must - transaction first - before a retry
                    // opens a fresh one.
                    await DisposeFailedAttemptAsync(tx, conn, persistentWriter, ex);
                    throw;
                }
            },
            ct
        );

        // Single attempt, but through the same IsCancellation funnel the retried region uses: a
        // token-cancelled commit must still surface as OperationCanceledException on the provider
        // (SqlClient) that reports one as a plain SqlException.
        return await DeadlockRetry.RunAsync(
            async token =>
            {
                if (persistentWriter)
                {
                    try
                    {
                        await using (executed.Transaction)
                        {
                            if (executed.Transaction is not null && !executed.Committed)
                            {
                                await executed.Transaction.CommitAsync(token);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _ownedWriter!.RecoverAfterFailure(executed.Connection, ex);
                        throw;
                    }
                }
                else
                {
                    await using (executed.Connection)
                    await using (executed.Transaction)
                    {
                        if (executed.Transaction is not null && !executed.Committed)
                        {
                            await executed.Transaction.CommitAsync(token);
                        }
                    }
                }

                return executed.Value;
            },
            static _ => false,
            maxAttempts: 1,
            ct,
            _dialect.IsCancellation
        );
    }

    /// <summary>
    /// Carries the still-open connection and transaction of a batch that executed cleanly out of the retried
    /// region, so a transaction it did not commit commits outside it.
    /// </summary>
    private readonly struct ExecutedBatch<T>
    {
        public readonly DbConnection Connection;
        public readonly DbTransaction? Transaction;
        public readonly bool Committed;
        public readonly T Value;

        public ExecutedBatch(DbConnection Connection, DbTransaction? Transaction, bool Committed, T Value)
        {
            this.Connection = Connection;
            this.Transaction = Transaction;
            this.Committed = Committed;
            this.Value = Value;
        }
    }

    /// <summary>
    /// Binds parameters before configuring the routine: the Postgres routine command text is built
    /// from the bound parameter list, so it must be populated first. Inline commands set the body up
    /// front and bind afterward.
    /// </summary>
    private DbCommand CreateBoundWriteCommand(
        DbConnection conn,
        DbTransaction? tx,
        StoreCommand command,
        StoreExecutionKind kind,
        Action<DbCommand> bind
    )
    {
        var cmd = conn.CreateCommand();
        try
        {
            cmd.CommandTimeout = _commandTimeoutSeconds;
            // SQLite joins the session-owned transaction; server commands own their database boundary.
            // The caller-transaction path always joins the supplied transaction.
            cmd.Transaction = tx;
            if (kind == StoreExecutionKind.Routine)
            {
                bind(cmd);
                _dialect.ConfigureRoutineCommand(cmd, Schema, command.RoutineName);
            }
            else
            {
                cmd.CommandText = _sql.Load(command.Operation);
                bind(cmd);
                _dialect.PrepareInlineCommand(cmd);
            }

            return cmd;
        }
        catch (Exception ex)
        {
            try
            {
                cmd.Dispose();
            }
            catch (Exception cleanup)
            {
                ActaLog.UnboundCommandDisposeFailed(_log, cleanup);
            }
            throw new ClientCommandFailure(ex);
        }
    }

    /// <summary>
    /// Server commands expose one business result set, after any that select no column. SQLite and outbox inline batches
    /// select the final result set. Drain completely before reporting success or committing a session-owned transaction.
    /// </summary>
    private async Task<IReadOnlyList<T>> ReadPrimaryRowsAsync<T>(
        DbCommand cmd,
        Func<DbDataReader, T> mapRow,
        StoreExecutionKind kind,
        bool returnsPayload,
        bool appendResultSets,
        IReadOnlyList<string>? statements,
        CancellationToken ct
    )
    {
        ValueTask<bool> NextRowAsync(DbDataReader reader) =>
            returnsPayload ? _dialect.ReadPayloadRowAsync(reader, ct) : new(reader.ReadAsync(ct));

        if (statements is { Count: > 1 })
        {
            var rows = new List<T>();
            var readPrimary = false;
            foreach (var statement in statements)
            {
                cmd.CommandText = statement;
                var partReader = await cmd.ExecuteReaderAsync(ct);
                await UseWriteResourceAsync(partReader, async reader =>
                {
                    if (kind == StoreExecutionKind.Inline && _dialect.ResultSetIsLast)
                    {
                        do
                        {
                            if (reader.FieldCount > 0)
                            {
                                if (!appendResultSets)
                                {
                                    rows.Clear();
                                }
                                while (await NextRowAsync(reader))
                                {
                                    rows.Add(MapRow(reader, mapRow));
                                }
                            }
                        } while (await reader.NextResultAsync(ct));
                    }
                    else
                    {
                        do
                        {
                            if (!readPrimary && reader.FieldCount > 0)
                            {
                                while (await NextRowAsync(reader))
                                {
                                    rows.Add(MapRow(reader, mapRow));
                                }

                                readPrimary = true;
                            }
                            else
                            {
                                while (await reader.ReadAsync(ct)) { }
                            }
                        } while (await reader.NextResultAsync(ct));
                    }

                    return 0;
                });
            }

            return rows;
        }

        var dataReader = await cmd.ExecuteReaderAsync(ct);
        return await UseWriteResourceAsync(dataReader, async reader =>
        {
            var rows = new List<T>();
            if (kind == StoreExecutionKind.Inline && _dialect.ResultSetIsLast)
            {
                do
                {
                    if (reader.FieldCount > 0)
                    {
                        if (!appendResultSets)
                        {
                            rows.Clear();
                        }
                        while (await NextRowAsync(reader))
                        {
                            rows.Add(MapRow(reader, mapRow));
                        }
                    }
                } while (await reader.NextResultAsync(ct));
            }
            else
            {
                while (reader.FieldCount == 0 && await reader.NextResultAsync(ct)) { }

                while (await NextRowAsync(reader))
                {
                    rows.Add(MapRow(reader, mapRow));
                }

                // A trailing statement can fail after the business rows arrived. Observe that failure
                // before reporting success, without applying the business mapper to unrelated result shapes.
                while (await reader.NextResultAsync(ct))
                {
                    while (await reader.ReadAsync(ct)) { }
                }
            }

            return rows;
        });
    }

    public Task<T> RunInTransactionAsync<T>(
        Func<DbTransaction, CancellationToken, Task<T>> action,
        Func<T, bool> commit,
        CancellationToken ct
    ) =>
        RunWithRetryAsync(
            async token =>
            {
                var persistentWriter = _ownedWriter is not null;
                var connection = await OpenWriteConnectionAsync(token);
                DbTransaction? transaction = null;
                T result;
                try
                {
                    transaction = _dialect.BeginOwnedWriteTransaction(connection) ?? await connection.BeginTransactionAsync(token);
                    result = await action(transaction, token);
                    // A transaction left uncommitted rolls back when it is disposed below.
                    if (commit(result))
                    {
                        await transaction.CommitAsync(token);
                    }
                }
                catch (Exception ex)
                {
                    // Disposing the uncommitted transaction rolls it back. The attempt's own failure is the one
                    // classified and thrown, whatever its cleanup does.
                    await DisposeFailedAttemptAsync(transaction, connection, persistentWriter, ex);
                    throw;
                }

                if (persistentWriter)
                {
                    try
                    {
                        await using (transaction)
                        {
                            return result;
                        }
                    }
                    catch (Exception ex)
                    {
                        _ownedWriter!.RecoverAfterFailure(connection, ex);
                        throw;
                    }
                }

                await using (connection)
                await using (transaction)
                {
                    return result;
                }
            },
            ct
        );

    public async Task<T> RunWithRetryAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        if (_writeQueue is null)
        {
            return await Run(action, ct);
        }

        await _writeQueue.WaitAsync(ct);
        try
        {
            if (_ownedWriter is null)
            {
                return await Run(action, ct);
            }

            await _ownedWriter.EnterWriteAsync(ct);
            try
            {
                return await Run(action, ct);
            }
            finally
            {
                _ownedWriter.ExitWrite();
            }
        }
        finally
        {
            _writeQueue.Release();
        }
    }

    private Task<T> Run<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct) =>
        UnwrapClientFailureAsync(() =>
            DeadlockRetry.RunAsync(
                action,
                ex => ex is not ClientCommandFailure && _dialect.IsTransientConflict(ex),
                _retryAttempts,
                ct,
                _dialect.IsCancellation
            )
        );
}
