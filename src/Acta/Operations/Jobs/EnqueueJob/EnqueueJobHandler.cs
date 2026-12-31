using System.Data.Common;
using Microsoft.Extensions.Options;

namespace Acta;

/// <summary>
/// <see cref="IJobs.EnqueueAsync(EnqueueJobRequest, CancellationToken)"/>: prepares the row, allocates its public
/// ref in C#, and inserts it. An owned enqueue wakes the namespace; one in the caller's transaction never does,
/// since Acta cannot know whether or when the caller commits.
/// </summary>
internal sealed class EnqueueJobHandler(IDbSession session, WorkerWakeupPublisher wakeup, IOptions<JobsOptions> options)
{
    /// <summary>
    /// The largest input a job may carry into a shared write, which keeps a full one far below the batch operation's
    /// ceiling.
    /// </summary>
    private const int MaxBatchedInputBytes = 32 * 1024;

    private readonly int _maxInlinePayloadBytes = options.Value.Advanced.MaxInlinePayloadBytes;

    private readonly EnqueueJobBatcher<EnqueueJobPending> _batcher = new(WriteAloneAsync, WriteTogetherAsync, MaxWritersFor(session));

    /// <summary>
    /// Keyed jobs share writes apart from unkeyed ones: a keyed write waits on a key another transaction holds, which
    /// never holds back an unkeyed caller, and unkeyed batches keep their plain path.
    /// </summary>
    private readonly EnqueueJobBatcher<EnqueueJobPending> _keyedBatcher = new(
        WriteAloneAsync,
        WriteTogetherAsync,
        MaxWritersFor(session),
        static job => DeduplicationScope(job.Row)
    );

    /// <summary>
    /// Scope tuple matching the database unique indexes: per namespace for roots, per parent for children.
    /// </summary>
    internal static (string Namespace, long ParentId, string Key)? DeduplicationScope(JobEnqueueValues row) =>
        row.IdempotencyKey is not { } key ? null
        : row.ParentJobId is { } parentId ? (string.Empty, parentId, key)
        : (row.NamespaceName, 0L, key);

    private static int MaxWritersFor(IDbSession session) => session is NoLedgerSession ? 6 : DefaultMaxWritersFor(session.Provider);

    /// <summary>Provider-tuned concurrent write cap before single enqueues coalesce into batches.</summary>
    internal static int DefaultMaxWritersFor(DbProvider provider) =>
        provider switch
        {
            DbProvider.Sqlite => 1,
            DbProvider.SqlServer => 3,
            DbProvider.Postgres => 6,
            _ => 6,
        };

    public async Task<EnqueueJobResponse> HandleAsync(EnqueueJobCommand command, CancellationToken ct)
    {
        var request = command.Request;
        StepContext.Enqueue(session, command.Transaction, request?.ParentJobId, wakeup);
        ArgumentNullException.ThrowIfNull(request);
        (request, var row) = JobEnqueue.Prepare(request, nameof(request), _maxInlinePayloadBytes);
        var jobRef = command.JobRef ?? JobRef.New().Value;

        using var span = JobTrace.StartEnqueue(ref row, byParent: command.ParentFence is not null, session.LedgerName);
        try
        {
            var response =
                command.Batch is { } batch && BatcherFor(row) is { } batcher
                    ? await batcher.EnqueueAsync(new EnqueueJobPending(request, row, jobRef, this, batch), ct)
                    : await WriteAsync(request, row, jobRef, command.Transaction, command.ParentFence, ct);
            span?.SetTag(JobTrace.JobRefTag, response.JobRef.ToString());
            return response;
        }
        catch (Exception ex) when (span is not null)
        {
            JobTrace.Fail(span, ex);
            throw;
        }
    }

    /// <summary>
    /// The batcher the job may share writes through, the keyed one for a keyed job. None for a large input, or under an
    /// ambient transaction (refused on its caller's own call).
    /// </summary>
    private EnqueueJobBatcher<EnqueueJobPending>? BatcherFor(JobEnqueueValues row) =>
        row.Input.Data.Length > MaxBatchedInputBytes || System.Transactions.Transaction.Current is not null ? null
        : row.IdempotencyKey is null ? _batcher
        : _keyedBatcher;

    /// <summary>Writes one job a batcher holds by itself, outside any caller transaction.</summary>
    private static Task<EnqueueJobResponse> WriteAloneAsync(EnqueueJobPending job, CancellationToken ct) =>
        job.Alone.WriteAsync(job.Request, job.Row, job.JobRef, transaction: null, parentFence: null, ct);

    private async Task<EnqueueJobResponse> WriteAsync(
        EnqueueJobRequest request,
        JobEnqueueValues row,
        Guid jobRef,
        DbTransaction? transaction,
        ExecutionFence? parentFence,
        CancellationToken ct
    )
    {
        var rows = await JobEnqueue.ExecuteAsync(() => InsertAsync(row, jobRef, transaction, parentFence, ct));
        if (rows.Count != 1)
        {
            throw new InvalidOperationException(
                $"Enqueue returned {rows.Count} outcomes for one input row. The enqueue_job routine must produce exactly one outcome."
            );
        }

        var outcome = new EnqueueJobResponse(rows[0].JobId, rows[0].JobRef, rows[0].Action);
        if (transaction is null && JobEnqueue.WakeReason(request, outcome.Action) is { } reason)
        {
            await wakeup.WakeAsync(WorkerWakeupChannel.WorkerNamespace(request.JobNamespace), reason, ct);
        }

        return outcome;
    }

    /// <summary>
    /// Writes already-prepared jobs, no two with one key, as one batch call, skipping redundant validation and dedup
    /// checks.
    /// </summary>
    private static async Task<IReadOnlyList<EnqueueJobResponse>> WriteTogetherAsync(IReadOnlyList<EnqueueJobPending> jobs)
    {
        var count = jobs.Count;
        var requests = new EnqueueJobRequest[count];
        var rows = new JobEnqueueValues[count];
        var jobRefs = new Guid[count];

        for (var i = 0; i < count; i++)
        {
            var item = jobs[i];
            requests[i] = item.Request;
            rows[i] = item.Row;
            jobRefs[i] = item.JobRef;
        }

        return (await jobs[0].Batch.HandlePreparedAsync(requests, rows, jobRefs, CancellationToken.None)).Jobs;
    }

    /// <summary>
    /// One <c>enqueue_job</c> call with the allocated ref, through <paramref name="transaction"/> when it is set, under
    /// <paramref name="parentFence"/> when a running handler starts the job as its child.
    /// </summary>
    internal Task<IReadOnlyList<EnqueueJobRow>> InsertAsync(
        JobEnqueueValues row,
        Guid jobRef,
        DbTransaction? transaction,
        ExecutionFence? parentFence,
        CancellationToken ct
    )
    {
        var command = new StoreCommand("EnqueueJob");
        var map = DbProjectionResolver.Resolve<EnqueueJobRow>(session.LedgerName);
        return transaction is null
            ? session.ExecuteAsync(command, Bind, map, ct)
            : session.ExecuteInTransactionAsync(transaction, command, Bind, map, ct);

        // Bound after the dialect's row, as the routine's two last arguments.
        void Bind(DbCommand cmd)
        {
            session.Dialect.BindEnqueueJob(cmd, row, jobRef, session.Schema);
            cmd.Add(session.Dialect, ActaSchema.Sql.ParentExecutionNumber, parentFence?.ExecutionNumber);
            cmd.Add(session.Dialect, ActaSchema.Sql.ParentWorkerId, parentFence?.WorkerId);
        }
    }
}

/// <summary>The (ordinal, id, ref, action) row the <c>enqueue_job</c> routine returns; its ordinal is always 0.</summary>
[DbProjection]
internal readonly struct EnqueueJobRow
{
    public readonly int Ordinal;
    public readonly long JobId;
    public readonly JobRef JobRef;
    public readonly EnqueueJobAction Action;

    public EnqueueJobRow(int Ordinal, long JobId, JobRef JobRef, EnqueueJobAction Action)
    {
        this.Ordinal = Ordinal;
        this.JobId = JobId;
        this.JobRef = JobRef;
        this.Action = Action;
    }
}

/// <summary>
/// A prepared job on its way to a writer, with the operation that writes it alone and the one that writes it beside
/// others.
/// </summary>
internal readonly struct EnqueueJobPending
{
    public readonly EnqueueJobRequest Request;
    public readonly JobEnqueueValues Row;
    public readonly Guid JobRef;
    public readonly EnqueueJobHandler Alone;
    public readonly EnqueueJobsHandler Batch;

    public EnqueueJobPending(
        EnqueueJobRequest Request,
        JobEnqueueValues Row,
        Guid JobRef,
        EnqueueJobHandler Alone,
        EnqueueJobsHandler Batch
    )
    {
        this.Request = Request;
        this.Row = Row;
        this.JobRef = JobRef;
        this.Alone = Alone;
        this.Batch = Batch;
    }
}

/// <summary>
/// Lets <paramref name="maxWriters"/> enqueues write at once. A job that finds them all busy waits, and the next writer
/// to finish hands its place to the job waiting longest, which writes every job waiting behind it in one batch. Under
/// load one commit then stores many jobs, and a quiet host writes each job at once, as if this were not here.
/// </summary>
internal sealed class EnqueueJobBatcher<TJob>(
    Func<TJob, CancellationToken, Task<EnqueueJobResponse>> writeOne,
    Func<IReadOnlyList<TJob>, Task<IReadOnlyList<EnqueueJobResponse>>> writeMany,
    int maxWriters,
    Func<TJob, (string Namespace, long ParentId, string Key)?>? dedupKey = null
)
{
    public const int MaxRows = 128;

    private readonly int _maxWriters = Math.Max(1, maxWriters);
    private readonly Lock _gate = new();

    /// <summary>The jobs no writer has taken, oldest first. One is here only while every writer is busy.</summary>
    private readonly LinkedList<EnqueueJobWaiter> _waiting = new();

    /// <summary>Reused under <see cref="_gate"/> during <see cref="TakeFollowers"/> to defer same-batch duplicate keys.</summary>
    private readonly HashSet<(string Namespace, long ParentId, string Key)> _batchKeys = [];
    private int _writers;

    public async Task<EnqueueJobResponse> EnqueueAsync(TJob job, CancellationToken ct)
    {
        LinkedListNode<EnqueueJobWaiter>? waiting = null;
        CancellationTokenRegistration withdrawal = default;
        lock (_gate)
        {
            if (_writers < _maxWriters)
            {
                _writers++;
            }
            else
            {
                // Registered before the gate opens, so no writer takes a job whose caller has already cancelled.
                var node = waiting = _waiting.AddLast(new EnqueueJobWaiter(job, aloneOnly: false));
                withdrawal = ct.UnsafeRegister((_, token) => Withdraw(node, token), null);
            }
        }

        if (waiting is not null)
        {
            var waiter = waiting.Value;
            bool leads;
            using (withdrawal)
            {
                // Goes on from the thread pool even when the place was handed over before this await began, so a write
                // that carries other callers' jobs never starts on a context its own caller may be blocking.
                leads = await waiter.Leads.Task.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            }

            // A batch took the job. One the database refused wrote nothing, so this job retries alone under the writer bound.
            if (!leads)
            {
                return waiter.Outcome ?? await WriteAloneBoundedAsync(job, ct).ConfigureAwait(false);
            }
        }

        try
        {
            // A caller that cancelled before its write began stores nothing and hands its place on.
            ct.ThrowIfCancellationRequested();
            if (waiting is not null && TakeFollowers(job) is { } followers)
            {
                try
                {
                    var batch = new TJob[followers.Count + 1];
                    batch[0] = job;
                    for (var i = 0; i < followers.Count; i++)
                    {
                        batch[i + 1] = followers[i].Job;
                    }

                    // Never cancelled: the write belongs to every caller in it.
                    var outcomes = await writeMany(batch).ConfigureAwait(false);
                    for (var i = 0; i < followers.Count; i++)
                    {
                        followers[i].Outcome = outcomes[i + 1];
                        followers[i].Leads.TrySetResult(false);
                    }

                    return outcomes[0];
                }
                catch (EnqueueRejectedException)
                {
                    for (var i = 0; i < followers.Count; i++)
                    {
                        followers[i].Leads.TrySetResult(false);
                    }
                }
                // Whether the batch was stored is unknown, so no job in it is written again; each caller gets the failure.
                catch (Exception ex)
                {
                    for (var i = 0; i < followers.Count; i++)
                    {
                        followers[i].Leads.TrySetException(ex);
                    }

                    throw;
                }
            }

            return await writeOne(job, ct).ConfigureAwait(false);
        }
        finally
        {
            PassTurn();
        }
    }

    /// <summary>Runs one rejected-batch follower's fallback write under the same writer concurrency bound.</summary>
    private async Task<EnqueueJobResponse> WriteAloneBoundedAsync(TJob job, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        LinkedListNode<EnqueueJobWaiter>? waiting = null;
        CancellationTokenRegistration withdrawal = default;
        lock (_gate)
        {
            if (_writers < _maxWriters)
            {
                _writers++;
            }
            else
            {
                var node = waiting = _waiting.AddLast(new EnqueueJobWaiter(job, aloneOnly: true));
                withdrawal = ct.UnsafeRegister((_, token) => Withdraw(node, token), null);
            }
        }

        if (waiting is not null)
        {
            using (withdrawal)
            {
                await waiting.Value.Leads.Task.ConfigureAwait(false);
            }
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            return await writeOne(job, ct).ConfigureAwait(false);
        }
        finally
        {
            PassTurn();
        }
    }

    /// <summary>
    /// A caller that cancels while its job waits takes the job back unwritten; once a writer has it, the cancel is
    /// ignored.
    /// </summary>
    private void Withdraw(LinkedListNode<EnqueueJobWaiter> waiting, CancellationToken ct)
    {
        lock (_gate)
        {
            if (waiting.List is null)
            {
                return;
            }

            _waiting.Remove(waiting);
        }

        waiting.Value.Leads.TrySetCanceled(ct);
    }

    /// <summary>
    /// The jobs waiting behind <paramref name="leader"/> up to <see cref="MaxRows"/>, skipping alone-only fallbacks
    /// and deferring any waiter whose idempotency key collides with one already taken into this batch.
    /// </summary>
    private List<EnqueueJobWaiter>? TakeFollowers(TJob leader)
    {
        List<EnqueueJobWaiter>? followers = null;
        var leaderKey = dedupKey?.Invoke(leader);
        lock (_gate)
        {
            try
            {
                var seededLeader = false;
                var node = _waiting.First;
                while (node is not null && (followers?.Count ?? 0) < MaxRows - 1)
                {
                    var next = node.Next;
                    var waiter = node.Value;
                    if (waiter.AloneOnly)
                    {
                        node = next;
                        continue;
                    }

                    if (dedupKey is not null && dedupKey(waiter.Job) is { } key)
                    {
                        if (!seededLeader)
                        {
                            seededLeader = true;
                            if (leaderKey is { } lk)
                            {
                                _batchKeys.Add(lk);
                            }
                        }

                        if (!_batchKeys.Add(key))
                        {
                            node = next;
                            continue;
                        }
                    }

                    _waiting.Remove(node);
                    (followers ??= []).Add(waiter);
                    node = next;
                }
            }
            finally
            {
                _batchKeys.Clear();
            }
        }

        return followers;
    }

    /// <summary>Gives this writer's place to the job waiting longest, or frees it when none waits.</summary>
    private void PassTurn()
    {
        lock (_gate)
        {
            if (_waiting.First is { } next)
            {
                _waiting.RemoveFirst();
                next.Value.Leads.TrySetResult(true);
            }
            else
            {
                _writers--;
            }
        }
    }

    /// <summary>
    /// A job waiting for a writer. <c>Leads</c> ends true when the job is given a writer's place, and false when another
    /// job's batch took it: <c>Outcome</c> is then what that batch stored for it, or null when the batch was refused.
    /// </summary>
    private sealed class EnqueueJobWaiter(TJob job, bool aloneOnly)
    {
        public TJob Job => job;

        public bool AloneOnly => aloneOnly;

        public TaskCompletionSource<bool> Leads { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public EnqueueJobResponse? Outcome { get; set; }
    }
}
