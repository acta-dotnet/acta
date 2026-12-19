using System.Data.Common;

namespace Acta;

/// <summary>
/// Internal relational execute surface the operation handlers use. Owns connection open, deadlock retry,
/// routine-vs-inline dispatch, provider-owned write transactions, and primary-result-set selection, so a
/// handler stays provider-free. Engine code calls the handlers, never this seam.
/// </summary>
internal interface IDbSession
{
    DbProvider Provider { get; }

    /// <summary>The dialect of the database this session reaches, which a handler built over the session binds with.</summary>
    ISqlDialect Dialect { get; }

    string Schema { get; }

    /// <summary>
    /// The name of the ledger this host holds, which every ref read through the session is addressed to: null when it
    /// holds none, when the ledger has no name, and for a producer's outbox table, whose refs are in no ledger yet.
    /// </summary>
    string? LedgerName { get; }

    Task<DbConnection> OpenConnectionAsync(CancellationToken ct);

    /// <summary>
    /// Begins the transaction of a database step on a connection of the step's own
    /// (<see cref="ISqlDialect.CreateCallerConnection"/>), opened on the calling thread: the first read of a property
    /// cannot await. The step disposes the transaction, then its <see cref="DbTransaction.Connection"/>.
    /// </summary>
    DbTransaction BeginStepTransaction();

    /// <summary>
    /// Commits a database step's transaction. Never cancelled: a commit its client abandons midway can still land.
    /// </summary>
    Task CommitStepTransactionAsync(DbTransaction transaction);

    /// <summary>Runs a read command loaded by SQL stem with no write transaction.</summary>
    Task<T> QueryAsync<T>(string stem, Action<DbCommand> bind, Func<DbDataReader, CancellationToken, Task<T>> read, CancellationToken ct);

    /// <summary>Runs a write command and maps every row of its primary result set.</summary>
    Task<IReadOnlyList<T>> ExecuteAsync<T>(
        StoreCommand command,
        Action<DbCommand> bind,
        Func<DbDataReader, T> mapRow,
        CancellationToken ct
    );

    /// <summary>
    /// Runs a write command through the caller's already-started <paramref name="transaction"/> and maps
    /// every row of its primary result set. Validates the transaction and provider up front, creates the
    /// command on <see cref="DbTransaction.Connection"/> and joins it to the transaction, then reuses the
    /// same binders and primary-result reader as the owned path. It never opens/disposes a connection or
    /// transaction, never begins/commits/rolls back, and applies no transient retry: the caller owns the
    /// transaction lifecycle and, on any failure, must roll back the whole transaction.
    /// </summary>
    Task<IReadOnlyList<T>> ExecuteInTransactionAsync<T>(
        DbTransaction transaction,
        StoreCommand command,
        Action<DbCommand> bind,
        Func<DbDataReader, T> mapRow,
        CancellationToken ct
    );

    /// <summary>Runs a write command and maps the single primary-set row, or null when none.</summary>
    Task<T?> ExecuteSingleAsync<T>(StoreCommand command, Action<DbCommand> bind, Func<DbDataReader, T> mapRow, CancellationToken ct)
        where T : class;

    /// <summary>Runs a write command that returns no result set.</summary>
    Task ExecuteAsync(StoreCommand command, Action<DbCommand> bind, CancellationToken ct);

    /// <summary>
    /// Runs <paramref name="action"/> in one transaction the session opens, and commits it when the action returns and
    /// <paramref name="commit"/> holds for what it returned; otherwise, and on a failure, rolls it back. For a write made of
    /// several named operations that must land together (a deploy): each joins through its command's transaction. Queued
    /// and retried as <see cref="RunWithRetryAsync"/> is, and a retry runs the whole action again in a new transaction.
    /// </summary>
    Task<T> RunInTransactionAsync<T>(Func<DbTransaction, CancellationToken, Task<T>> action, Func<T, bool> commit, CancellationToken ct);

    /// <summary>
    /// Runs <paramref name="action"/> under the session's bounded transient-conflict retry, in the owned write queue
    /// when the database has one. For raw writes composed outside the named operations (the test support's table
    /// writes); named operations retry and queue already.
    /// </summary>
    Task<T> RunWithRetryAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct);
}
