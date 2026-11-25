using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Acta.EntityFrameworkCore;

/// <summary>
/// Writes a context's staged jobs inside the transaction of its save, last, as EF Core commits it. The commit hook runs
/// inside the execution strategy once per attempt, so a retried save writes its jobs again in the new transaction.
/// </summary>
internal sealed class ActaSaveInterceptor : ISaveChangesInterceptor, IDbTransactionInterceptor
{
    public static readonly ActaSaveInterceptor Instance = new();

    private static readonly ConditionalWeakTable<DbContext, Pending> States = new();

    public static bool IsRegistered(IDbContextOptions options) =>
        options.FindExtension<CoreOptionsExtension>()?.Interceptors?.Contains(Instance) == true;

    public static StagedJob Stage(DbContext db, Func<IJobs, DbTransaction, CancellationToken, Task<EnqueueJobResponse>> send)
    {
        ArgumentNullException.ThrowIfNull(db);
        var name = db.GetType().Name;
        if (!IsRegistered(db.GetService<IDbContextOptions>()))
        {
            throw new InvalidOperationException(
                $"{name} is not registered for Acta: add .UseActa() to its options where the context is registered, for example "
                    + $"services.AddDbContext<{name}>(o => o.UseNpgsql(connectionString).UseActa())."
            );
        }
        _ = Jobs(db);
        var pending = Get(db);
        if (pending is null)
        {
            pending = new Pending(db.ContextId.Lease);
            States.AddOrUpdate(db, pending);
        }
        var handle = new StagedJob();
        pending.Jobs.Add((send, handle));
        return handle;
    }

    public InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result) =>
        Get(eventData.Context) is { Jobs.Count: > 0 }
            ? throw new InvalidOperationException(
                $"{eventData.Context!.GetType().Name} has staged Acta jobs, and Acta enqueues asynchronously only: call "
                    + "SaveChangesAsync. Nothing was written, and the jobs stay staged."
            )
            : result;

    public async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default
    )
    {
        if (eventData.Context is not { } db || Get(db) is not { Jobs.Count: > 0 } pending)
        {
            return result;
        }
        // A save a later interceptor refused before it began never reached the hooks that end it.
        End(db, pending);
        if (db.Database.CurrentTransaction is not null)
        {
            return result;
        }
        if (!db.ChangeTracker.HasChanges())
        {
            await SendInOwnTransactionAsync(db, pending, cancellationToken);
            return InterceptionResult<int>.SuppressWithResult(0);
        }
        // EF Core writes one statement without a transaction unless told otherwise, and the jobs need one.
        pending.Restore = db.Database.AutoTransactionBehavior;
        db.Database.AutoTransactionBehavior = AutoTransactionBehavior.Always;
        return result;
    }

    public async ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default
    )
    {
        if (eventData.Context is { } db && Get(db) is { Restore: not null } pending)
        {
            pending.Written = await SendAsync(db, pending, transaction, cancellationToken);
        }
        return result;
    }

    public async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData,
        int result,
        CancellationToken cancellationToken = default
    )
    {
        if (eventData.Context is not { } db || Get(db) is not { Jobs.Count: > 0 } pending)
        {
            return result;
        }
        if (pending.Restore is null)
        {
            if (db.Database.CurrentTransaction is { } transaction)
            {
                // The application's transaction: the jobs join it, and the wake waits for its commit.
                Accept(pending, await SendAsync(db, pending, transaction.GetDbTransaction(), cancellationToken));
                pending.WakeOnCommit = true;
            }
            return result;
        }
        var written = pending.Written;
        End(db, pending);
        if (written is not null)
        {
            Accept(pending, written);
            await WakeAsync(db);
        }
        else if (result == 0)
        {
            await SendInOwnTransactionAsync(db, pending, cancellationToken);
        }
        else
        {
            throw new InvalidOperationException(
                $"EF Core saved {db.GetType().Name} without a transaction of its own, as inside an ambient TransactionScope, so its "
                    + "staged Acta jobs were not written. They stay staged."
            );
        }
        return result;
    }

    public Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default) =>
        SaveChangesCanceledAsync(eventData, cancellationToken);

    /// <summary>EF Core reports a cancelled save here, never to <see cref="SaveChangesFailedAsync"/>.</summary>
    public Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is { } db && Get(db) is { } pending)
        {
            End(db, pending);
        }
        return Task.CompletedTask;
    }

    /// <summary>The commit of the application's own transaction; a synchronous commit leaves the job to the poll.</summary>
    public async Task TransactionCommittedAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default
    )
    {
        if (eventData.Context is { } db && Get(db) is { WakeOnCommit: true } pending)
        {
            pending.WakeOnCommit = false;
            await WakeAsync(db);
        }
    }

    /// <summary>The staged jobs of the context's current use: a pooled context is one instance across rentals, each with its own lease.</summary>
    private static Pending? Get(DbContext? db) =>
        db is not null && States.TryGetValue(db, out var pending) && pending.Lease == db.ContextId.Lease ? pending : null;

    private static IServiceProvider Services(DbContext db) =>
        db.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider
        ?? throw new InvalidOperationException(
            $"{db.GetType().Name} was not created by the container that holds Acta: register it with AddDbContext, "
                + "AddDbContextPool, or AddDbContextFactory beside UseActa(...)."
        );

    private static IJobs Jobs(DbContext db) => Services(db).GetRequiredService<IJobs>();

    private static async Task<EnqueueJobResponse[]> SendAsync(
        DbContext db,
        Pending pending,
        DbTransaction transaction,
        CancellationToken ct
    )
    {
        var jobs = Jobs(db);
        var written = new EnqueueJobResponse[pending.Jobs.Count];
        for (var i = 0; i < written.Length; i++)
        {
            written[i] = await pending.Jobs[i].Send(jobs, transaction, ct);
        }
        return written;
    }

    /// <summary>The unit for jobs staged on a save that writes nothing else, where EF Core opens no transaction.</summary>
    private static async Task SendInOwnTransactionAsync(DbContext db, Pending pending, CancellationToken cancellationToken)
    {
        var written = await db
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(
                async ct =>
                {
                    await using var transaction = await db.Database.BeginTransactionAsync(ct);
                    var answers = await SendAsync(db, pending, transaction.GetDbTransaction(), ct);
                    await transaction.CommitAsync(ct);
                    return answers;
                },
                cancellationToken
            );
        Accept(pending, written);
        await WakeAsync(db);
    }

    private static void Accept(Pending pending, EnqueueJobResponse[] written)
    {
        for (var i = 0; i < written.Length; i++)
        {
            pending.Jobs[i].Handle.Receipt = written[i];
        }
        pending.Jobs.Clear();
    }

    private static void End(DbContext db, Pending pending)
    {
        if (pending.Restore is { } behavior)
        {
            db.Database.AutoTransactionBehavior = behavior;
        }
        pending.Restore = null;
        pending.Written = null;
    }

    /// <summary>
    /// Wakes a worker once the jobs have committed. A wake that fails or is cancelled is logged and leaves the job to the
    /// worker's poll: the save has committed, and an exception here would report it as failed.
    /// </summary>
    private static async Task WakeAsync(DbContext db)
    {
        var services = Services(db);
        try
        {
            await services
                .GetRequiredService<IWorkerWakeup>()
                .WakeAsync(WorkerWakeupChannel.AllWorkerNamespaces, WorkerWakeupReason.WorkAvailable);
        }
        catch (Exception exception)
        {
            if (services.GetService<ILoggerFactory>() is { } loggers)
            {
                var log = new ActaLog.NonThrowingLogger(loggers.CreateLogger("Acta.EntityFrameworkCore"));
                ActaLog.WakePublishFailed(log, exception, WorkerWakeupChannel.AllWorkerNamespacesName);
            }
        }
    }

    private sealed class Pending(int lease)
    {
        public int Lease { get; } = lease;

        public List<(Func<IJobs, DbTransaction, CancellationToken, Task<EnqueueJobResponse>> Send, StagedJob Handle)> Jobs { get; } = [];

        /// <summary>The behaviour a save that forced its own transaction restores when it ends; null outside such a save.</summary>
        public AutoTransactionBehavior? Restore { get; set; }

        /// <summary>The answers of the jobs the save's latest attempt wrote, kept until its commit returns.</summary>
        public EnqueueJobResponse[]? Written { get; set; }

        public bool WakeOnCommit { get; set; }
    }
}
