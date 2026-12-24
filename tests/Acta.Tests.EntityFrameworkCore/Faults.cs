using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Acta.Tests.EntityFrameworkCore;

/// <summary>
/// Counts the transactions a context begins, and fails a save once with a real transient error of its provider: before
/// the commit (after Acta wrote its jobs, since this interceptor is added after <c>UseActa()</c>), after a commit that
/// landed, or on the order insert.
/// </summary>
public sealed class Faults(DbProvider provider) : IDbTransactionInterceptor, IDbCommandInterceptor
{
    private int _begun;
    private int _beforeCommit;
    private int _afterCommit;
    private int _onInsert;

    public int Begun => Volatile.Read(ref _begun);

    /// <summary>Runs inside the save's transaction once, after Acta wrote its jobs and before the commit.</summary>
    public Func<Task>? BeforeCommit { get; set; }

    public void FailBeforeCommitOnce() => _beforeCommit = 1;

    public void FailAfterCommitOnce() => _afterCommit = 1;

    public void FailOnOrderInsertOnce() => _onInsert = 1;

    public ValueTask<DbTransaction> TransactionStartedAsync(
        DbConnection connection,
        TransactionEndEventData eventData,
        DbTransaction result,
        CancellationToken cancellationToken = default
    )
    {
        Interlocked.Increment(ref _begun);
        return ValueTask.FromResult(result);
    }

    public async ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default
    )
    {
        if (BeforeCommit is { } hook)
        {
            BeforeCommit = null;
            await hook();
        }
        if (Interlocked.Exchange(ref _beforeCommit, 0) == 1)
        {
            await ThrowTransientAsync(transaction.Connection!, transaction);
        }
        return result;
    }

    public async Task TransactionCommittedAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default
    )
    {
        if (Interlocked.Exchange(ref _afterCommit, 0) == 1)
        {
            await ThrowTransientAsync(eventData.Context!.Database.GetDbConnection(), null);
        }
    }

    public async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default
    )
    {
        // SQL Server writes several rows as one MERGE.
        if (
            command.CommandText.Contains("shop_orders", StringComparison.Ordinal)
            && (
                command.CommandText.Contains("INSERT", StringComparison.Ordinal)
                || command.CommandText.Contains("MERGE", StringComparison.Ordinal)
            )
            && Interlocked.Exchange(ref _onInsert, 0) == 1
        )
        {
            await ThrowTransientAsync(command.Connection!, command.Transaction);
        }
        return result;
    }

    private async Task ThrowTransientAsync(DbConnection connection, DbTransaction? transaction)
    {
        switch (provider)
        {
            case DbProvider.Postgres:
                throw new PostgresException("injected transient failure", "ERROR", "ERROR", "40001");
            case DbProvider.SqlServer:
                // SqlException has no public constructor, so the server raises a real one, with a number the strategy retries.
                await using (var command = connection.CreateCommand())
                {
                    command.Transaction = transaction;
                    command.CommandText = "THROW 51000, 'injected transient failure', 1;";
                    await command.ExecuteNonQueryAsync();
                }
                throw new InvalidOperationException("THROW did not throw.");
            default:
                throw new SqliteException("injected transient failure", 5);
        }
    }
}

/// <summary>A retrying strategy for SQLite, whose EF Core provider ships none, on EF Core's public base.</summary>
public sealed class SqliteRetryingStrategy(ExecutionStrategyDependencies dependencies)
    : ExecutionStrategy(dependencies, 3, TimeSpan.FromMilliseconds(50))
{
    protected override bool ShouldRetryOn(Exception exception) => exception is SqliteException { SqliteErrorCode: 5 };
}
