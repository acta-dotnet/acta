using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Acta.Tests.Conformance.Testing;

/// <summary>
/// One producer-staged external-outbox row a spec seeds directly (the relay never inserts; producers
/// do). Mirrors the canonical columns the claim projects and the relay finalizes under.
/// </summary>
public readonly record struct OutboxSeed(
    Guid JobRef,
    string JobNamespace,
    string JobName,
    byte InputFormatId,
    byte[]? Input,
    string? IdempotencyKey,
    byte? PriorityCode,
    DateTime CreatedAtUtc,
    DateTime NextAttemptAtUtc,
    byte StatusCode,
    int FailureCount,
    Guid? ClaimToken = null,
    DateTime? ClaimUntilUtc = null,
    string? Meta = null
);

/// <summary>The relay-visible state of one source row, read back for assertions.</summary>
public readonly record struct OutboxRowState(
    bool Exists,
    byte StatusCode,
    int FailureCount,
    Guid? ClaimToken,
    DateTime? ClaimUntilUtc,
    DateTime NextAttemptAtUtc,
    string? LastError
);

/// <summary>A producer transaction a spec holds open, staging through the provider's extension until it ends.</summary>
public sealed class OutboxProducer(DbConnection connection, DbTransaction transaction, Func<Acta.EnqueueJobRequest, Task<JobRef>> stage)
    : IAsyncDisposable
{
    /// <summary>Stages one record and answers its job's ref, which the staging call returns before the transaction ends.</summary>
    public Task<JobRef> StageAsync(Acta.EnqueueJobRequest request) => stage(request);

    public Task CommitAsync() => transaction.CommitAsync();

    public Task RollbackAsync() => transaction.RollbackAsync();

    public async ValueTask DisposeAsync()
    {
        await transaction.DisposeAsync();
        await connection.DisposeAsync();
    }
}

/// <summary>Opens the provider's outbox source over <paramref name="table"/>, the one place the fixture's connection is unboxed.</summary>
internal static class OutboxFixtureExtensions
{
    public static OutboxOperations.Source OpenOutboxSource(this IConformanceFixture fixture, string table, bool unqualified = false) =>
        OutboxOperations.OpenSource((IDbSession)fixture.CreateOutboxConnection(table, unqualified));
}

/// <summary>
/// The real provider source over a session that can inject a failure or a stall at a chosen source call (the
/// crash and overlap windows the specs prove) while every call still runs against the real provider database.
/// </summary>
internal sealed class HookedOutboxStore
{
    public HookedOutboxStore(IDbSession inner) => Source = OutboxOperations.OpenSource(new HookedSession(inner, stem => stem switch
                {
                    "RemoveClaimedOutbox" when BeforeRemove is { } hook => hook(),
                    "ListQuarantinedOutboxIds" when BeforeListIds is { } hook => hook(),
                    "RequeueQuarantinedOutbox" when BeforeRequeue is { } hook => hook(),
                    _ => Task.CompletedTask,
                }));

    /// <summary>When set, awaited just before the claimed rows are removed (models a crash after the target commit).</summary>
    public Func<Task>? BeforeRemove { get; set; }

    /// <summary>When set, awaited just before a command's target rows are read (holds a relay pass before it plans).</summary>
    public Func<Task>? BeforeListIds { get; set; }

    /// <summary>When set, awaited just before an operator requeue runs (holds a relay pass after it planned its command).</summary>
    public Func<Task>? BeforeRequeue { get; set; }

    public OutboxOperations.Source Source { get; }
}

/// <summary>
/// The real jobs operations with the owned batch enqueue over the ledger session, able to raise a chosen exception
/// instead of enqueuing, so a spec proves the relay's behavior when the target ingestion path fails (an infrastructure
/// failure that releases the claim, or a deterministic rejection that reschedules).
/// </summary>
internal sealed class HookedJobSubmission
{
    public HookedJobSubmission(IServiceProvider services)
    {
        var session = new HookedSession(services.GetRequiredService<IDbSession>(), stem =>
        {
            if (stem == "ListJobsByRef")
            {
                HeldRefReads++;
            }
            return FailInstead is { } make && stem.StartsWith("Enqueue", StringComparison.Ordinal) ? throw make() : Task.CompletedTask;
        });
        var wakeup = services.GetRequiredService<WorkerWakeupPublisher>();
        var options = services.GetRequiredService<IOptions<JobsOptions>>();
        var enqueueJob = new EnqueueJobHandler(session, wakeup, options);
        Jobs = ActivatorUtilities.CreateInstance<JobsOperations>(
            services,
            enqueueJob,
            new EnqueueJobsHandler(enqueueJob, session, wakeup, options),
            new ListJobsByRefHandler(session)
        );
    }

    /// <summary>When set, invoked to obtain an exception to throw before the real enqueue runs.</summary>
    public Func<Exception>? FailInstead { get; set; }

    /// <summary>How many times the relay read which of its refs the ledger holds, which it does only after a failed enqueue.</summary>
    public int HeldRefReads { get; private set; }

    public JobsOperations Jobs { get; }
}

/// <summary>A real session that awaits a hook, given the SQL stem, before each named command runs.</summary>
internal sealed class HookedSession(IDbSession inner, Func<string, Task> before) : IDbSession
{
    public DbProvider Provider => inner.Provider;

    public ISqlDialect Dialect => inner.Dialect;

    public string Schema => inner.Schema;

    public string? LedgerName => inner.LedgerName;

    public Task<DbConnection> OpenConnectionAsync(CancellationToken ct) => inner.OpenConnectionAsync(ct);

    public Task<DbTransaction> BeginStepTransactionAsync(CancellationToken ct) => inner.BeginStepTransactionAsync(ct);

    public Task CommitStepTransactionAsync(DbTransaction transaction) => inner.CommitStepTransactionAsync(transaction);

    public async Task<T> QueryAsync<T>(
        string stem,
        Action<DbCommand> bind,
        Func<DbDataReader, CancellationToken, Task<T>> read,
        CancellationToken ct
    )
    {
        await before(stem);
        return await inner.QueryAsync(stem, bind, read, ct);
    }

    public async Task<IReadOnlyList<T>> ExecuteAsync<T>(
        StoreCommand command,
        Action<DbCommand> bind,
        Func<DbDataReader, T> mapRow,
        CancellationToken ct
    )
    {
        await before(command.Operation);
        return await inner.ExecuteAsync(command, bind, mapRow, ct);
    }

    public async Task<IReadOnlyList<T>> ExecuteInTransactionAsync<T>(
        DbTransaction transaction,
        StoreCommand command,
        Action<DbCommand> bind,
        Func<DbDataReader, T> mapRow,
        CancellationToken ct
    )
    {
        await before(command.Operation);
        return await inner.ExecuteInTransactionAsync(transaction, command, bind, mapRow, ct);
    }

    public async Task<T?> ExecuteSingleAsync<T>(
        StoreCommand command,
        Action<DbCommand> bind,
        Func<DbDataReader, T> mapRow,
        CancellationToken ct
    )
        where T : class
    {
        await before(command.Operation);
        return await inner.ExecuteSingleAsync(command, bind, mapRow, ct);
    }

    public async Task ExecuteAsync(StoreCommand command, Action<DbCommand> bind, CancellationToken ct)
    {
        await before(command.Operation);
        await inner.ExecuteAsync(command, bind, ct);
    }

    public Task<T> RunInTransactionAsync<T>(
        Func<DbTransaction, CancellationToken, Task<T>> action,
        Func<T, bool> commit,
        CancellationToken ct
    ) => inner.RunInTransactionAsync(action, commit, ct);

    public Task<T> RunWithRetryAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct) =>
        inner.RunWithRetryAsync(action, ct);
}
