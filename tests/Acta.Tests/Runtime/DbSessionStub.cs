using System.Data.Common;

namespace Acta.Tests.Runtime;

/// <summary>
/// An <see cref="IDbSession"/> whose every call throws <see cref="NotSupportedException"/>, so reaching the
/// database is visible. A test overrides only the calls its handler is meant to make.
/// </summary>
internal class DbSessionStub : IDbSession
{
    public virtual DbProvider Provider => DbProvider.Sqlite;

    /// <summary>SQLite's; a test whose handler binds through another SQLite dialect sets that one.</summary>
    public ISqlDialect Dialect { get; init; } = new SqliteDialect();

    public virtual string Schema => "main";

    public virtual string? LedgerName => null;

    public virtual Task<DbConnection> OpenConnectionAsync(CancellationToken ct) => throw new NotSupportedException();

    public virtual Task<DbTransaction> BeginStepTransactionAsync(CancellationToken ct) => throw new NotSupportedException();

    public virtual Task CommitStepTransactionAsync(DbTransaction transaction) => throw new NotSupportedException();

    public virtual Task<T> QueryAsync<T>(
        string stem,
        Action<DbCommand> bind,
        Func<DbDataReader, CancellationToken, Task<T>> read,
        CancellationToken ct
    ) => throw new NotSupportedException();

    public virtual Task<IReadOnlyList<T>> ExecuteAsync<T>(
        StoreCommand command,
        Action<DbCommand> bind,
        Func<DbDataReader, T> mapRow,
        CancellationToken ct
    ) => throw new NotSupportedException();

    public virtual Task<IReadOnlyList<T>> ExecuteInTransactionAsync<T>(
        DbTransaction transaction,
        StoreCommand command,
        Action<DbCommand> bind,
        Func<DbDataReader, T> mapRow,
        CancellationToken ct
    ) => throw new NotSupportedException();

    public virtual Task<T?> ExecuteSingleAsync<T>(
        StoreCommand command,
        Action<DbCommand> bind,
        Func<DbDataReader, T> mapRow,
        CancellationToken ct
    )
        where T : class => throw new NotSupportedException();

    public virtual Task ExecuteAsync(StoreCommand command, Action<DbCommand> bind, CancellationToken ct) =>
        throw new NotSupportedException();

    public virtual Task<T> RunInTransactionAsync<T>(
        Func<DbTransaction, CancellationToken, Task<T>> action,
        Func<T, bool> commit,
        CancellationToken ct
    ) => throw new NotSupportedException();

    public virtual Task<T> RunWithRetryAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct) =>
        throw new NotSupportedException();
}
