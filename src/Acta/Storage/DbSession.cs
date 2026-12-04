using System.Data.Common;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Acta;

/// <summary>
/// Provider-backed execute surface. Owns connection open, deadlock retry, routine-vs-inline dispatch,
/// provider-owned write transactions, and primary-result-set selection so handlers stay provider-free.
/// </summary>
internal sealed class DbSession : IDbSession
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
        _commandTimeoutSeconds = (int)Math.Ceiling(options.CommandTimeout.TotalSeconds);
        _retryAttempts = Math.Max(1, options.DeadlockRetryAttempts);
        _log = new ActaLog.NonThrowingLogger(log ?? NullLogger<DbSession>.Instance);
        _writeQueue = dialect.OwnedWriteQueue(options.ConnectionString);
        _ledgers = ledgers;
        _peer = peer;
    }

    public DbProvider Provider { get; }

    public ISqlDialect Dialect => _dialect;

    public string Schema { get; }

    // A handler reads this before a peer's first connection has loaded its ledger: until then a peer is addressed by the
    // name its host registered it under, which the check that follows proves the ledger answers to.
    public string? LedgerName => _ledgers?.Current?.Ledger?.LedgerName ?? _peer?.Name;

    public async Task<DbConnection> OpenConnectionAsync(CancellationToken ct)
    {
        // Acta-owned connections never enlist in an ambient System.Transactions scope: the driver defaults
        // (Enlist=true) would silently give an owned enqueue the transactional contract, and a second
        // connection in the scope forces distributed-transaction escalation the providers cannot honor.
        // The explicit paths (ExecuteInTransactionAsync, the staging extensions) supply their transaction
        // directly and never reach here, so only owned opens are rejected.
        if (System.Transactions.Transaction.Current is not null)
        {
            throw new InvalidOperationException(
                "An ambient System.Transactions.TransactionScope is active, and Acta-owned connections never "
                    + "enlist in one. Rewrite to one of: pass the open transaction to the transactional IJobs "
                    + "enqueue overload for an atomic commit in the same database; stage through the provider "
                    + "outbox primitive (AddToActaOutboxAsync) for a different database; or wrap this call in a "
                    + "TransactionScope(TransactionScopeOption.Suppress) for a deliberate independent Acta commit."
            );
        }

        // Before this call holds a connection, since the check reads the ledger on one of its own.
        if (_peer is not null && Volatile.Read(ref _peerChecked) == 0 && !_checkingPeer.Value)
        {
            _checkingPeer.Value = true;
            try
            {
                await _peer.RunAsync(ct);
            }
            finally
            {
                _checkingPeer.Value = false;
            }

            Volatile.Write(ref _peerChecked, 1);
        }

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
            await DisposeFailedAttemptAsync(null, connection);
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
            (cmd, kind, statements, token) => ReadPrimaryRowsAsync(cmd, mapRow, kind, command.ReturnsPayload, statements, token),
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
            (cmd, kind, statements, token) => ReadPrimaryRowsAsync(cmd, mapRow, kind, command.ReturnsPayload, statements, token),
            ct
        );
        return rows.Count > 0 ? rows[^1] : null;
    }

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
                        ReadPrimaryRowsAsync(c, mapRow, kind, command.ReturnsPayload, statements, token)
                    );
                },
                static _ => false,
                maxAttempts: 1,
                ct,
                _dialect.IsCancellation
            )
        );
    }

    /// <summary>
    /// Structural validation only (no database-identity probe): the transaction must be attached to an
    /// open connection of this provider's concrete ADO.NET type. Fails before any command executes.
    /// </summary>
    private DbConnection ValidateCallerTransaction(DbTransaction transaction)
    {
        var connection = CallerTransaction.RequireOpenConnection(transaction);
        return !_dialect.OwnsConnection(connection)
            ? throw new ArgumentException(
                $"The supplied transaction is bound to a '{connection.GetType().Name}', which is not the {Provider} provider this "
                    + "Acta client is configured for.",
                nameof(transaction)
            )
            : connection;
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
            return await ExecuteThenCommitCoreAsync(command, bind, execute, ct);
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
        var executed = await Run(
            async token =>
            {
                var conn = await OpenConnectionAsync(token);
                DbTransaction? tx = null;
                try
                {
                    tx = _dialect.BeginOwnedWriteTransaction(conn);
                    var statements = cachedStatements ??= LoadSplitStatements(conn, command, kind);
                    var multiStatement = statements is { Count: > 1 };
                    var block =
                        tx is null && kind == StoreExecutionKind.Inline ? _dialect.BeginInlineWriteTransaction(conn, multiStatement) : null;
                    tx ??= block;
                    var cmd = CreateBoundWriteCommand(conn, tx, command, kind, bind);
                    var value = await UseWriteResourceAsync(cmd, c => execute(c, kind, multiStatement ? statements : null, token));
                    if (block is not null)
                    {
                        // A conflict at this commit aborted the batch, so the batch runs again. A lost connection is
                        // no conflict: whether the commit landed is unknown, and it is never replayed.
                        await block.CommitAsync(token);
                    }

                    return new ExecutedBatch<T>(conn, tx, Committed: block is not null, value);
                }
                catch
                {
                    // Roll the failed attempt back here rather than leaning on a scope exit: the
                    // connection and transaction outlive this lambda on the success path, so only the
                    // throwing path may dispose them, and it must - transaction first - before a retry
                    // opens a fresh one.
                    await DisposeFailedAttemptAsync(tx, conn);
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
                await using (executed.Connection)
                await using (executed.Transaction)
                {
                    if (executed.Transaction is not null && !executed.Committed)
                    {
                        await executed.Transaction.CommitAsync(token);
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
    /// Tears a failed attempt down without ever becoming the failure itself. The transaction goes first (its dispose
    /// rolls back) and the connection goes regardless, because a rollback on a connection the database already aborted
    /// is the likeliest thing here to throw, and losing the connection to it would leak one per failed attempt. Both
    /// teardown failures are swallowed so the attempt's own exception propagates: DeadlockRetry classifies whatever
    /// leaves this scope, and a dispose exception in its place would hide a transient and abandon a retry that would
    /// have succeeded. Each is still logged at warning, since a connection that failed to dispose never returns to the pool.
    /// </summary>
    private async ValueTask DisposeFailedAttemptAsync(DbTransaction? tx, DbConnection conn)
    {
        try
        {
            if (tx is not null)
            {
                await tx.DisposeAsync();
            }
        }
        catch (Exception ex)
        {
            ActaLog.TransactionRollbackFailed(_log, ex);
        }
        finally
        {
            try
            {
                await conn.DisposeAsync();
            }
            catch (Exception ex)
            {
                ActaLog.ConnectionDisposeFailed(_log, ex);
            }
        }
    }

    /// <summary>
    /// Carries the still-open connection and transaction of a batch that executed cleanly out of the retried
    /// region, so a transaction it did not commit commits outside it.
    /// </summary>
    private readonly record struct ExecutedBatch<T>(DbConnection Connection, DbTransaction? Transaction, bool Committed, T Value);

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

    private IReadOnlyList<string>? LoadSplitStatements(DbConnection conn, StoreCommand command, StoreExecutionKind kind)
    {
        if (kind != StoreExecutionKind.Inline || !_dialect.SplitInlineStatements(conn))
        {
            return null;
        }

        var statements = SqlStatementSplitter.Split(_sql.Load(command.Operation));
        return statements.Count > 1 ? statements : null;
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
                                rows.Clear();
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
                    rows.Clear();
                    while (await NextRowAsync(reader))
                    {
                        rows.Add(MapRow(reader, mapRow));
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

    private static T MapRow<T>(DbDataReader reader, Func<DbDataReader, T> mapRow)
    {
        try
        {
            return mapRow(reader);
        }
        catch (Exception ex)
        {
            throw new ClientCommandFailure(ex);
        }
    }

    /// <summary>
    /// A mapper/binder/teardown exception is never evidence that the database aborted the operation.
    /// Preserves its original public exception while excluding it from provider conflict classification.
    /// </summary>
    private sealed class ClientCommandFailure(Exception cause) : ActaException("Client command processing failed.", cause);

    private async Task<T> UseWriteResourceAsync<TResource, T>(TResource resource, Func<TResource, Task<T>> execute)
        where TResource : IAsyncDisposable
    {
        T result;
        try
        {
            result = await execute(resource);
        }
        catch
        {
            try
            {
                await resource.DisposeAsync();
            }
            catch (Exception cleanup)
            {
                ActaLog.CommandDisposeFailed(_log, cleanup);
            }
            throw;
        }

        try
        {
            await resource.DisposeAsync();
        }
        catch (Exception ex)
        {
            throw new ClientCommandFailure(ex);
        }
        return result;
    }

    private static async Task<T> UnwrapClientFailureAsync<T>(Func<Task<T>> execute)
    {
        try
        {
            return await execute();
        }
        catch (ClientCommandFailure ex)
        {
            ExceptionDispatchInfo.Throw(ex.InnerException!);
            throw;
        }
    }

    public Task<T> RunInTransactionAsync<T>(
        Func<DbTransaction, CancellationToken, Task<T>> action,
        Func<T, bool> commit,
        CancellationToken ct
    ) =>
        RunWithRetryAsync(
            async token =>
            {
                var connection = await OpenConnectionAsync(token);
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
                catch
                {
                    // Disposing the uncommitted transaction rolls it back. The attempt's own failure is the one
                    // classified and thrown, whatever its cleanup does.
                    await DisposeFailedAttemptAsync(transaction, connection);
                    throw;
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
            return await Run(action, ct);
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
