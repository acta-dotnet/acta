using System.Data.Common;
using System.Runtime.ExceptionServices;

namespace Acta;

internal sealed partial class DbSession
{
    public void Dispose() => _ownedWriter?.Dispose();

    public ValueTask DisposeAsync() => _ownedWriter is { } writer ? writer.DisposeAsync() : ValueTask.CompletedTask;

    private async Task EnsureAmbientAndPeerCheckedAsync(CancellationToken ct)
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
    }

    private async Task<DbConnection> OpenWriteConnectionAsync(CancellationToken ct)
    {
        if (_ownedWriter is null)
        {
            return await OpenConnectionAsync(ct);
        }

        await EnsureAmbientAndPeerCheckedAsync(ct);
        var connection = await _ownedWriter.OpenWriterAsync(ct);
        if (Volatile.Read(ref _connectionVerified) == 0)
        {
            await _dialect.VerifyOwnedConnectionAsync(connection, ct);
            Volatile.Write(ref _connectionVerified, 1);
        }
        return connection;
    }

    /// <summary>
    /// Tears a failed attempt down without ever becoming the failure itself. The transaction goes first (its dispose
    /// rolls back) and the connection goes regardless (or resets on a persistent writer if rollback or handle state
    /// fails). Teardown failures are swallowed so the attempt's own exception propagates to DeadlockRetry.
    /// </summary>
    private async ValueTask DisposeFailedAttemptAsync(DbTransaction? tx, DbConnection conn, bool persistentWriter, Exception? cause)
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
            if (persistentWriter)
            {
                try
                {
                    _ownedWriter!.RecoverAfterFailure(conn, cause);
                }
                catch (Exception ex)
                {
                    ActaLog.ConnectionDisposeFailed(_log, ex);
                }
            }
            else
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
    }

    private (DbCommand Command, bool Cached) CreateOwnedWriteCommand(
        DbConnection conn,
        DbTransaction? tx,
        StoreCommand command,
        StoreExecutionKind kind,
        Action<DbCommand> bind
    )
    {
        if (_ownedWriter is null || kind != StoreExecutionKind.Inline)
        {
            return (CreateBoundWriteCommand(conn, tx, command, kind, bind), false);
        }

        var cmd = _ownedWriter.PrepareWriteCommand(
            conn,
            tx,
            _sql.Load(command.Operation),
            _commandTimeoutSeconds,
            c =>
            {
                try
                {
                    bind(c);
                }
                catch (Exception ex)
                {
                    throw new ClientCommandFailure(ex);
                }
            },
            out var cached
        );
        return (cmd, cached);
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

    private IReadOnlyList<string>? LoadSplitStatements(DbConnection conn, StoreCommand command, StoreExecutionKind kind)
    {
        if (kind != StoreExecutionKind.Inline || !_dialect.SplitInlineStatements(conn))
        {
            return null;
        }

        var statements = SqlStatementSplitter.Split(_sql.Load(command.Operation));
        return statements.Count > 1 ? statements : null;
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

    private async Task<T> UseOwnedWriteCommandAsync<T>(DbCommand command, bool cached, Func<DbCommand, Task<T>> execute)
    {
        if (_ownedWriter is null)
        {
            return await UseWriteResourceAsync(command, execute);
        }

        T result;
        try
        {
            result = await execute(command);
        }
        catch
        {
            try
            {
                _ownedWriter.ReturnWriteCommand(command, cached, faulted: true);
            }
            catch (Exception cleanup)
            {
                ActaLog.CommandDisposeFailed(_log, cleanup);
            }
            throw;
        }

        try
        {
            _ownedWriter.ReturnWriteCommand(command, cached, faulted: false);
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
}
