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

    private readonly int _maxInlinePayloadBytes = options.Value.MaxInlinePayloadBytes;

    private readonly EnqueueJobBatcher<EnqueueJobPending> _batcher = new(
        static (job, ct) => job.Alone.WriteAsync(job.Request, job.Row, job.JobRef, transaction: null, parentFence: null, ct),
        WriteTogetherAsync
    );

    public async Task<EnqueueJobResponse> HandleAsync(EnqueueJobCommand command, CancellationToken ct)
    {
        var request = command.Request;
        (request, var row) = JobEnqueue.Prepare(request, nameof(request), _maxInlinePayloadBytes);
        var jobRef = command.JobRef ?? JobRef.New().Value;

        return command.Batch is { } batch && Batchable(row)
            ? await _batcher.EnqueueAsync(new EnqueueJobPending(request, row, jobRef, this, batch), ct)
            : await WriteAsync(request, row, jobRef, command.Transaction, command.ParentFence, ct);
    }

    /// <summary>
    /// Whether the job may share a write. Two jobs with one idempotency key answer each other only in separate
    /// writes, and an ambient transaction is refused on its caller's own call.
    /// </summary>
    private static bool Batchable(JobEnqueueValues row) =>
        row.IdempotencyKey is null && row.Input.Data.Length <= MaxBatchedInputBytes && System.Transactions.Transaction.Current is null;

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

    /// <summary>The jobs as one call of the batch operation, each under the ref its caller was already given.</summary>
    private static async Task<IReadOnlyList<EnqueueJobResponse>> WriteTogetherAsync(IReadOnlyList<EnqueueJobPending> jobs)
    {
        var command = new EnqueueJobsCommand([.. jobs.Select(job => job.Request)], JobRefs: [.. jobs.Select(job => job.JobRef)]);
        return (await jobs[0].Batch.HandleAsync(command, CancellationToken.None)).Jobs;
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
internal readonly record struct EnqueueJobRow(int Ordinal, long JobId, JobRef JobRef, EnqueueJobAction Action);

/// <summary>
/// A prepared job on its way to a writer, with the operation that writes it alone and the one that writes it beside
/// others.
/// </summary>
internal readonly record struct EnqueueJobPending(
    EnqueueJobRequest Request,
    JobEnqueueValues Row,
    Guid JobRef,
    EnqueueJobHandler Alone,
    EnqueueJobsHandler Batch
);

/// <summary>
/// Lets <see cref="MaxWriters"/> enqueues write at once. A job that finds them all busy waits, and the next writer to
/// finish hands its place to the job waiting longest, which writes every job waiting behind it in one batch. Under
/// load one commit then stores many jobs, and a quiet host writes each job at once, as if this were not here.
/// </summary>
internal sealed class EnqueueJobBatcher<TJob>(
    Func<TJob, CancellationToken, Task<EnqueueJobResponse>> writeOne,
    Func<IReadOnlyList<TJob>, Task<IReadOnlyList<EnqueueJobResponse>>> writeMany
)
{
    public const int MaxWriters = 16;
    public const int MaxRows = 128;

    private readonly Lock _gate = new();

    /// <summary>The jobs no writer has taken, oldest first. One is here only while every writer is busy.</summary>
    private readonly LinkedList<EnqueueJobWaiter> _waiting = new();
    private int _writers;

    public async Task<EnqueueJobResponse> EnqueueAsync(TJob job, CancellationToken ct)
    {
        LinkedListNode<EnqueueJobWaiter>? waiting = null;
        CancellationTokenRegistration withdrawal = default;
        lock (_gate)
        {
            if (_writers < MaxWriters)
            {
                _writers++;
            }
            else
            {
                // Registered before the gate opens, so no writer takes a job whose caller has already cancelled.
                var node = waiting = _waiting.AddLast(new EnqueueJobWaiter(job));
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

            // A batch took the job. One the database refused wrote nothing, and the job's own enqueue answers for it.
            if (!leads)
            {
                return waiter.Outcome ?? await writeOne(job, ct).ConfigureAwait(false);
            }
        }

        try
        {
            // A caller that cancelled before its write began stores nothing and hands its place on.
            ct.ThrowIfCancellationRequested();
            if (waiting is not null && TakeFollowers() is { } followers)
            {
                try
                {
                    // Never cancelled: the write belongs to every caller in it.
                    var outcomes = await writeMany([job, .. followers.Select(follower => follower.Job)]).ConfigureAwait(false);
                    for (var i = 0; i < followers.Count; i++)
                    {
                        followers[i].Outcome = outcomes[i + 1];
                        followers[i].Leads.TrySetResult(false);
                    }

                    return outcomes[0];
                }
                catch (EnqueueRejectedException)
                {
                    foreach (var follower in followers)
                    {
                        follower.Leads.TrySetResult(false);
                    }
                }
                // Whether the batch was stored is unknown, so no job in it is written again; each caller gets the failure.
                catch (Exception ex)
                {
                    foreach (var follower in followers)
                    {
                        follower.Leads.TrySetException(ex);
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
    /// The jobs waiting behind a job that was just given a writer's place, as many as its batch holds; null when none
    /// waits.
    /// </summary>
    private List<EnqueueJobWaiter>? TakeFollowers()
    {
        List<EnqueueJobWaiter>? followers = null;
        lock (_gate)
        {
            while ((followers?.Count ?? 0) < MaxRows - 1 && _waiting.First is { } next)
            {
                _waiting.RemoveFirst();
                (followers ??= []).Add(next.Value);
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
    private sealed class EnqueueJobWaiter(TJob job)
    {
        public TJob Job => job;

        public TaskCompletionSource<bool> Leads { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public EnqueueJobResponse? Outcome { get; set; }
    }
}
