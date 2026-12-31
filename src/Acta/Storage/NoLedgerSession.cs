using System.Data.Common;

namespace Acta;

/// <summary>
/// The session of a hub, a host that selects no provider: every call that would reach a database refuses with one
/// message, and the operations above it resolve as on any host.
/// </summary>
internal sealed class NoLedgerSession : IDbSession
{
    public const string Message =
        "This host has no ledger of its own: it selects no provider and reaches other ledgers by their API. "
        + "Make the call in an application that selects a provider, or over HTTP with the ledger's name in X-Acta-Ledger.";

    public DbProvider Provider => throw Refuse();

    public ISqlDialect Dialect => throw Refuse();

    public string Schema => throw Refuse();

    public string? LedgerName => null;

    public Task<DbConnection> OpenConnectionAsync(CancellationToken ct) => throw Refuse();

    public Task<DbTransaction> BeginStepTransactionAsync(CancellationToken ct) => throw Refuse();

    public Task CommitStepTransactionAsync(DbTransaction transaction) => throw Refuse();

    public Task<T> QueryAsync<T>(
        string stem,
        Action<DbCommand> bind,
        Func<DbDataReader, CancellationToken, Task<T>> read,
        CancellationToken ct
    ) => throw Refuse();

    public Task<IReadOnlyList<T>> ExecuteAsync<T>(
        StoreCommand command,
        Action<DbCommand> bind,
        Func<DbDataReader, T> mapRow,
        CancellationToken ct
    ) => throw Refuse();

    public Task<IReadOnlyList<T>> ExecuteInTransactionAsync<T>(
        DbTransaction transaction,
        StoreCommand command,
        Action<DbCommand> bind,
        Func<DbDataReader, T> mapRow,
        CancellationToken ct
    ) => throw Refuse();

    public Task<T?> ExecuteSingleAsync<T>(StoreCommand command, Action<DbCommand> bind, Func<DbDataReader, T> mapRow, CancellationToken ct)
        where T : class => throw Refuse();

    public Task ExecuteAsync(StoreCommand command, Action<DbCommand> bind, CancellationToken ct) => throw Refuse();

    public Task<T> RunInTransactionAsync<T>(
        Func<DbTransaction, CancellationToken, Task<T>> action,
        Func<T, bool> commit,
        CancellationToken ct
    ) => throw Refuse();

    public Task<T> RunWithRetryAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct) => throw Refuse();

    private static LedgerRequiredException Refuse() => new(Message);
}
