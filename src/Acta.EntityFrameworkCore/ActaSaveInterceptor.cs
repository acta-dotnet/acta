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
/// Writes a context's staged jobs inside the transaction of its save, last, as EF Core commits it: enqueued in the ledger
/// under <c>UseActa</c>, as outbox rows under <c>UseActaOutbox</c>. The commit hook runs inside the execution strategy once
/// per attempt, so a retried save writes its jobs again in the new transaction.
/// </summary>
internal sealed class ActaSaveInterceptor(ActaOutbox? outbox) : ISaveChangesInterceptor, IDbTransactionInterceptor, IDbCommandInterceptor
{
    public static readonly ActaSaveInterceptor Instance = new(null);

    private static readonly ConditionalWeakTable<DbContext, Pending> States = new();

    /// <summary>The outbox the context stages into, null when it enqueues in the ledger.</summary>
    public ActaOutbox? Outbox => outbox;

    public static ActaSaveInterceptor? Find(IDbContextOptions options) =>
        options.FindExtension<CoreOptionsExtension>()?.Interceptors?.OfType<ActaSaveInterceptor>().FirstOrDefault();

    /// <summary>
    /// Stages a job for the context's next save: <paramref name="enqueue"/> writes it under <c>UseActa</c>, and the outbox
    /// stages <paramref name="value"/> under <c>UseActaOutbox</c>; <paramref name="builtAtSave"/> is the input type of a
    /// job the save builds, null for one built now.
    /// </summary>
    public static StagedJob Stage<T>(
        DbContext db,
        Func<IJobs, DbTransaction, CancellationToken, Task<EnqueueJobResponse>> enqueue,
        Func<T> value,
        Action<JobEnqueueOptionsBuilder>? configure,
        Type? builtAtSave
    )
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(db);
        var name = db.GetType().Name;
        var interceptor = Find(db.GetService<IDbContextOptions>())
            ?? throw new InvalidOperationException(
                $"{name} is not registered for Acta: add .UseActa(), or .UseActaOutbox() to stage outbox rows, to its options "
                    + $"where the context is registered, for example services.AddDbContext<{name}>(o => o.UseNpgsql(connectionString).UseActa())."
            );
        var options = BuildOptions(configure);
        Func<IJobs?, DbTransaction, CancellationToken, Task<Answer>> send;
        if (interceptor.Outbox is { } staging)
        {
            var insert = staging.Stage(db, value, options, builtAtSave);
            send = async (_, transaction, ct) => new Answer(null, await insert(transaction, ct));
        }
        else
        {
            var services = Services(db);
            _ = services.GetRequiredService<IJobs>();
            var routing = services.GetService<JobRequestRouting>();
            var routes = routing?.Routes ?? JobManifestRegistry.Loaded.Routes;
            if (builtAtSave is null)
            {
                var immediate = value();
                if (immediate is IJobCall immediateCall)
                {
                    immediateCall.Route.ThrowIfUninitialized();
                }
                else
                {
                    routes.Resolve(typeof(T), options?.JobNamespace);
                }
            }
            else if (!typeof(IJobCall).IsAssignableFrom(typeof(T)))
            {
                routes.Resolve(typeof(T), options?.JobNamespace);
            }
            send = routing is not null
                ? async (jobs, transaction, ct) =>
                {
                    var receipt = await jobs!.EnqueueAsync(transaction, routing.FromInput(value(), options), ct);
                    return new Answer(receipt, receipt.JobRef);
                }
                : async (jobs, transaction, ct) =>
                {
                    var receipt = await enqueue(jobs!, transaction, ct);
                    return new Answer(receipt, receipt.JobRef);
                };
        }
        var pending = Get(db);
        if (pending is null)
        {
            pending = new Pending(db.ContextId.Lease);
            States.AddOrUpdate(db, pending);
            // A pooled context restores its handlers at each rental, which starts a new pending set.
            db.SavingChanges += Saving;
            db.SavedChanges += Saved;
            db.SaveChangesFailed += Saved;
        }
        var handle = new StagedJob();
        pending.Jobs.Add(new StagedEntry(send, (routing, opts) => routing.FromInput(value(), opts), options, handle));
        return handle;
    }

    public InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        RefuseOutsideStep(eventData.Context);
        if (Get(eventData.Context) is not { Jobs.Count: > 0 } pending)
        {
            return result;
        }
        // Refused before it began, so no event ends this save.
        pending.Saving = false;
        throw new InvalidOperationException(
            $"{eventData.Context!.GetType().Name} has staged Acta jobs, and Acta enqueues asynchronously only: call "
                + "SaveChangesAsync. Nothing was written, and the jobs stay staged."
        );
    }

    public ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default
    )
    {
        RefuseOutsideStep(eventData.Context);
        if (eventData.Context is not { } db || Get(db) is not { Jobs.Count: > 0 } pending)
        {
            return ValueTask.FromResult(result);
        }
        // A save a later interceptor refused before it began never reached the hooks that end it.
        End(db, pending);
        // A save an earlier interceptor suppressed writes nothing, so its jobs stay staged.
        if (result.HasResult)
        {
            return ValueTask.FromResult(result);
        }
        pending.Restore = db.Database.AutoTransactionBehavior;
        pending.Application = db.Database.CurrentTransaction?.TransactionId;
        if (pending.Application is null)
        {
            // EF Core writes one statement without a transaction unless told otherwise, and the jobs need one.
            db.Database.AutoTransactionBehavior = AutoTransactionBehavior.Always;
        }
        return ValueTask.FromResult(result);
    }

    /// <summary>
    /// Refuses a save inside a database step's body on a context the step did not hand out: it would commit outside the
    /// step's transaction. A context that stages outbox rows writes to another database and is not watched.
    /// </summary>
    private void RefuseOutsideStep(DbContext? db)
    {
        if (outbox is null && db is not null && DbStepContext.Running is { } step && !step.Handed.ContainsValue(db))
        {
            var name = db.GetType().Name;
            throw new InvalidOperationException(
                $"This {name} was not handed out by the database step '{step.Name}', so its save would commit outside the "
                    + $"step's transaction. Save through step.Db<{name}>() inside the body."
            );
        }
    }

    /// <summary>
    /// Marks the transaction the save's own statements run in, whose commit is the one that writes its jobs. A save a
    /// later interceptor refused runs no statement, so no commit after it writes them.
    /// </summary>
    public ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default
    )
    {
        if (eventData.CommandSource == CommandSource.SaveChanges && Get(eventData.Context) is { Restore: not null } pending)
        {
            pending.Transaction = eventData.Context!.Database.CurrentTransaction?.TransactionId;
        }
        return ValueTask.FromResult(result);
    }

    public async ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default
    )
    {
        if (eventData.Context is { } db && Get(db) is { Restore: not null } pending && pending.Transaction == eventData.TransactionId)
        {
            pending.Written = await SendAsync(db, pending, transaction, 0, cancellationToken);
        }
        return result;
    }

    public async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData,
        int result,
        CancellationToken cancellationToken = default
    )
    {
        if (eventData.Context is not { } db || Get(db) is not { Restore: not null } pending)
        {
            return result;
        }
        var written = pending.Written;
        var application = pending.Application;
        End(db, pending);
        // Jobs the save's own transaction committed are done, even when a later completion hook has begun another.
        if (written is not null)
        {
            Accept(pending, written);
            await WakeAsync(db);
        }
        else if (application is not null && db.Database.CurrentTransaction?.TransactionId != application)
        {
            throw new InvalidOperationException(
                $"{db.GetType().Name} saved in the application's transaction, which ended before Acta wrote its staged jobs, so "
                    + "they were not written. They stay staged."
            );
        }
        else if (db.Database.CurrentTransaction is { } transaction)
        {
            // The application's transaction: the jobs join it, and the wake waits for its commit. A save that accepts nothing
            // leaves them staged until that commit, and a later save in it writes only the jobs it has not.
            Answer[] joined = pending.Joined is { } earlier && earlier.Transaction == transaction.TransactionId ? earlier.Answers : [];
            Answer[] answers =
            [
                .. joined,
                .. await SendAsync(db, pending, transaction.GetDbTransaction(), joined.Length, cancellationToken),
            ];
            if (pending.AcceptAll)
            {
                Accept(pending, answers);
            }
            else
            {
                pending.Joined = (transaction.TransactionId, answers);
            }
            pending.WakeOnCommit = transaction.TransactionId;
        }
        else if (eventData.EntitiesSavedCount == 0)
        {
            // The save wrote nothing else, so EF Core opened no transaction to write the jobs in.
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

    /// <summary>
    /// EF Core reports a cancelled save here, never to <see cref="SaveChangesFailedAsync"/>, and raises no event that ends
    /// it. Jobs the save's own transaction committed before a later hook failed are written, so they are accepted rather
    /// than left staged for a second write.
    /// </summary>
    public async Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is { } db && Get(db) is { } pending)
        {
            pending.Saving = false;
            var committed = pending.Committed;
            End(db, pending);
            if (committed is not null)
            {
                Accept(pending, committed);
                await WakeAsync(db);
            }
        }
    }

    public InterceptionResult RollingBackToSavepoint(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result)
    {
        RefuseSavepointRollback(eventData);
        return result;
    }

    public ValueTask<InterceptionResult> RollingBackToSavepointAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default
    )
    {
        RefuseSavepointRollback(eventData);
        return ValueTask.FromResult(result);
    }

    /// <summary>
    /// Refuses a rollback to a savepoint in a transaction a save has written staged jobs into. EF Core reports the
    /// rollback and not its savepoint, so Acta cannot tell whether the jobs' rows go with it, and it has taken them as
    /// written. The rollback EF Core makes itself, of a save that failed, goes back to that save's start, past no job.
    /// </summary>
    private static void RefuseSavepointRollback(TransactionEventData eventData)
    {
        if (Get(eventData.Context) is { Saving: false } pending && pending.WakeOnCommit == eventData.TransactionId)
        {
            throw new InvalidOperationException(
                $"{eventData.Context!.GetType().Name} wrote staged Acta jobs into this transaction, and a rollback to a savepoint "
                    + "may undo their rows where Acta has taken them as written. Roll the whole transaction back."
            );
        }
    }

    /// <summary>The commit of the application's own transaction; a synchronous commit leaves the job to the poll.</summary>
    public async Task TransactionCommittedAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default
    )
    {
        if (eventData.Context is not { } db || Get(db) is not { } pending)
        {
            return;
        }
        Committed(pending, eventData.TransactionId);
        if (pending.WakeOnCommit == eventData.TransactionId)
        {
            pending.WakeOnCommit = null;
            await WakeAsync(db);
        }
    }

    public void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData)
    {
        if (Get(eventData.Context) is { } pending)
        {
            Committed(pending, eventData.TransactionId);
        }
    }

    /// <summary>Records what the committed transaction wrote, and accepts the jobs saves that accepted nothing left in it.</summary>
    private static void Committed(Pending pending, Guid transaction)
    {
        if (pending.Transaction == transaction && pending.Written is not null)
        {
            pending.Committed = pending.Written;
        }
        if (pending.Joined is { } joined && joined.Transaction == transaction)
        {
            Accept(pending, joined.Answers);
        }
    }

    /// <summary>Records whether a save accepts its changes, which the save interceptor's event data does not carry.</summary>
    private static void Saving(object? sender, SavingChangesEventArgs e)
    {
        if (Get(sender as DbContext) is { } pending)
        {
            pending.AcceptAll = e.AcceptAllChangesOnSuccess;
            pending.Saving = true;
        }
    }

    /// <summary>The end of a save, whether it wrote or failed.</summary>
    private static void Saved(object? sender, EventArgs e)
    {
        if (Get(sender as DbContext) is { } pending)
        {
            pending.Saving = false;
        }
    }

    /// <summary>The jobs staged on the context that no save has written.</summary>
    public static int StagedCount(DbContext db) => Get(db)?.Jobs.Count ?? 0;

    /// <summary>The staged jobs of the context's current use: a pooled context is one instance across rentals, each with its own lease.</summary>
    private static Pending? Get(DbContext? db) =>
        db is not null && States.TryGetValue(db, out var pending) && pending.Lease == db.ContextId.Lease ? pending : null;

    private static IServiceProvider Services(DbContext db) =>
        db.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider
        ?? throw new InvalidOperationException(
            $"{db.GetType().Name} was not created by the container that holds Acta: register it with AddDbContext, "
                + "AddDbContextPool, or AddDbContextFactory beside AddActa(...)."
        );

    internal static IJobs Jobs(DbContext db) => Services(db).GetRequiredService<IJobs>();

    private const int MaxBatchRows = JobsOperations.MaxBatchRows;
    private const long MaxBatchPayloadBytes = JobsOperations.MaxBatchPayloadBytes;

    /// <summary>
    /// Writes the staged jobs from <paramref name="from"/> on: batches multiple jobs into
    /// <see cref="IJobs.EnqueueJobsAsync(DbTransaction, IReadOnlyList{EnqueueJobRequest}, CancellationToken)"/> waves
    /// under <c>UseActa</c> when <see cref="JobRequestRouting"/> is registered, splitting waves before a duplicate
    /// idempotency key or batch cap so same-save deduplication and FIFO order match sequential enqueues.
    /// </summary>
    private async Task<Answer[]> SendAsync(DbContext db, Pending pending, DbTransaction transaction, int from, CancellationToken ct)
    {
        var count = pending.Jobs.Count - from;
        var written = new Answer[count];
        if (outbox is null)
        {
            var services = Services(db);
            var jobs = services.GetRequiredService<IJobs>();
            if (count > 1 && services.GetService<JobRequestRouting>() is { } routing)
            {
                var requests = new EnqueueJobRequest[count];
                for (var i = 0; i < count; i++)
                {
                    var entry = pending.Jobs[from + i];
                    requests[i] = entry.BuildRequest(routing, entry.Options);
                }

                await SendWavesAsync(jobs, transaction, requests, written, ct);
                return written;
            }

            for (var i = 0; i < count; i++)
            {
                written[i] = await pending.Jobs[from + i].Send(jobs, transaction, ct);
            }
            return written;
        }

        for (var i = 0; i < count; i++)
        {
            written[i] = await pending.Jobs[from + i].Send(null, transaction, ct);
        }
        return written;
    }

    private static async Task SendWavesAsync(
        IJobs jobs,
        DbTransaction transaction,
        EnqueueJobRequest[] requests,
        Answer[] written,
        CancellationToken ct
    )
    {
        HashSet<(long? ParentJobId, string? NamespaceScope, string IdempotencyKey)>? seen = null;
        var waveStart = 0;
        long waveBytes = 0;

        for (var i = 0; i < requests.Length; i++)
        {
            var req = requests[i];
            var payloadBytes = req.Input.Data.Length;
            (long? ParentJobId, string? NamespaceScope, string IdempotencyKey)? key = req.IdempotencyKey is { } rawKey
                ? (req.ParentJobId, req.ParentJobId is null ? (req.JobNamespace ?? "").Trim().ToLowerInvariant() : null, rawKey.Trim())
                : null;

            var hitDuplicate = key is { } candidate && seen is not null && seen.Contains(candidate);
            var hitLimit = i > waveStart && (i - waveStart >= MaxBatchRows || waveBytes + payloadBytes > MaxBatchPayloadBytes);
            if (hitDuplicate || hitLimit)
            {
                await DispatchWaveAsync(jobs, transaction, requests, written, waveStart, i - waveStart, ct);
                seen?.Clear();
                waveStart = i;
                waveBytes = 0;
            }

            if (key is { } activeKey)
            {
                seen ??= [];
                seen.Add(activeKey);
            }

            waveBytes += payloadBytes;
        }

        await DispatchWaveAsync(jobs, transaction, requests, written, waveStart, requests.Length - waveStart, ct);
    }

    private static async Task DispatchWaveAsync(
        IJobs jobs,
        DbTransaction transaction,
        EnqueueJobRequest[] requests,
        Answer[] written,
        int start,
        int length,
        CancellationToken ct
    )
    {
        if (length == 1)
        {
            var receipt = await jobs.EnqueueAsync(transaction, requests[start], ct);
            written[start] = new Answer(receipt, receipt.JobRef);
            return;
        }

        IReadOnlyList<EnqueueJobRequest> slice =
            start == 0 && length == requests.Length ? requests : new ArraySegment<EnqueueJobRequest>(requests, start, length);
        var batch = await jobs.EnqueueJobsAsync(transaction, slice, ct);
        for (var i = 0; i < length; i++)
        {
            written[start + i] = new Answer(batch.Jobs[i], batch.Jobs[i].JobRef);
        }
    }

    private static JobEnqueueOptions? BuildOptions(Action<JobEnqueueOptionsBuilder>? configure)
    {
        if (configure is null)
        {
            return null;
        }

        var builder = new JobEnqueueOptionsBuilder();
        configure(builder);
        return builder.Build();
    }

    /// <summary>
    /// The unit for jobs staged on a save that writes nothing else, where EF Core opens no transaction. It is marked as a
    /// save's own transaction is, so a commit that landed before a later hook failed is accepted, not written again.
    /// </summary>
    private async Task SendInOwnTransactionAsync(DbContext db, Pending pending, CancellationToken cancellationToken)
    {
        var written = await db
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(
                async ct =>
                {
                    if (pending.Committed is { } committed)
                    {
                        return committed;
                    }
                    await using var transaction = await db.Database.BeginTransactionAsync(ct);
                    pending.Transaction = transaction.TransactionId;
                    pending.Written = await SendAsync(db, pending, transaction.GetDbTransaction(), 0, ct);
                    await transaction.CommitAsync(ct);
                    return pending.Written;
                },
                cancellationToken
            );
        End(db, pending);
        Accept(pending, written);
        await WakeAsync(db);
    }

    /// <summary>Accepts the first staged jobs, the ones <paramref name="written"/> answers; a job staged after them stays staged.</summary>
    private static void Accept(Pending pending, Answer[] written)
    {
        for (var i = 0; i < written.Length; i++)
        {
            pending.Jobs[i].Handle.Receipt = written[i].Receipt;
            pending.Jobs[i].Handle.Ref = written[i].Ref;
        }
        pending.Jobs.RemoveRange(0, written.Length);
        pending.Joined = null;
    }

    private static void End(DbContext db, Pending pending)
    {
        if (pending.Restore is { } behavior)
        {
            db.Database.AutoTransactionBehavior = behavior;
        }
        pending.Restore = null;
        pending.Application = null;
        pending.Transaction = null;
        pending.Written = null;
        pending.Committed = null;
    }

    /// <summary>
    /// Wakes a worker once the jobs have committed; outbox rows wake none, since the relay polls. A wake that fails or is
    /// cancelled is logged and leaves the job to the worker's poll: the save has committed, and an exception here would
    /// report it as failed.
    /// </summary>
    private async Task WakeAsync(DbContext db)
    {
        if (outbox is not null)
        {
            return;
        }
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

        public List<StagedEntry> Jobs { get; } = [];

        /// <summary>Whether the save in progress accepts its changes on success, as <c>SaveChangesAsync(false)</c> does not.</summary>
        public bool AcceptAll { get; set; } = true;

        /// <summary>Whether a save is in progress: a rollback to a savepoint is then EF Core's own.</summary>
        public bool Saving { get; set; }

        /// <summary>
        /// The answers of the first staged jobs, written into the application's transaction by saves that accepted nothing:
        /// its commit accepts them, and another transaction writes them again.
        /// </summary>
        public (Guid Transaction, Answer[] Answers)? Joined { get; set; }

        /// <summary>The behaviour the save Acta takes part in restores when it ends; null outside such a save.</summary>
        public AutoTransactionBehavior? Restore { get; set; }

        /// <summary>The application's transaction the save began in, the only one its jobs may join.</summary>
        public Guid? Application { get; set; }

        /// <summary>The transaction the save's latest attempt writes its statements in.</summary>
        public Guid? Transaction { get; set; }

        /// <summary>The answers of the jobs the save's latest attempt wrote, kept until its commit returns.</summary>
        public Answer[]? Written { get; set; }

        /// <summary>
        /// The answers of the latest attempt whose transaction committed. A later attempt that fails before its commit leaves
        /// these, not its own, as what the save wrote.
        /// </summary>
        public Answer[]? Committed { get; set; }

        /// <summary>The application's transaction the jobs joined, whose commit wakes a worker.</summary>
        public Guid? WakeOnCommit { get; set; }
    }

    /// <summary>What writing one staged job answered: the enqueue's receipt under <c>UseActa</c>, and the job's ref.</summary>
    private readonly struct Answer
    {
        public readonly EnqueueJobResponse? Receipt;
        public readonly JobRef Ref;

        public Answer(EnqueueJobResponse? Receipt, JobRef Ref)
        {
            this.Receipt = Receipt;
            this.Ref = Ref;
        }
    }

    private readonly struct StagedEntry
    {
        public readonly Func<IJobs?, DbTransaction, CancellationToken, Task<Answer>> Send;
        public readonly Func<JobRequestRouting, JobEnqueueOptions?, EnqueueJobRequest> BuildRequest;
        public readonly JobEnqueueOptions? Options;
        public readonly StagedJob Handle;

        public StagedEntry(
            Func<IJobs?, DbTransaction, CancellationToken, Task<Answer>> Send,
            Func<JobRequestRouting, JobEnqueueOptions?, EnqueueJobRequest> BuildRequest,
            JobEnqueueOptions? Options,
            StagedJob Handle
        )
        {
            this.Send = Send;
            this.BuildRequest = BuildRequest;
            this.Options = Options;
            this.Handle = Handle;
        }
    }
}
