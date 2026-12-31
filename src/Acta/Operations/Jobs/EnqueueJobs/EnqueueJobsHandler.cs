using System.Data.Common;
using System.Globalization;
using Microsoft.Extensions.Options;

namespace Acta;

/// <summary>
/// <see cref="IJobs.EnqueueJobsAsync(IReadOnlyList{EnqueueJobRequest}, CancellationToken)"/>: prepares every row,
/// rejects same-batch duplicate keys, and inserts the batch in one statement. An owned batch wakes each due
/// namespace once; one in the caller's transaction never wakes.
/// </summary>
internal sealed class EnqueueJobsHandler(
    EnqueueJobHandler enqueueJob,
    IDbSession session,
    WorkerWakeupPublisher wakeup,
    IOptions<JobsOptions> options
)
{
    /// <summary>
    /// Under SQL Server's 5,000-lock escalation threshold per index: a batch at the threshold can escalate to a table
    /// lock on jobs for its whole transaction, stalling every locking reader of jobs behind it.
    /// </summary>
    internal const int MaxRows = 1000;
    internal const long MaxPayloadBytes = 64L * 1024 * 1024;

    private readonly int _maxInlinePayloadBytes = options.Value.Advanced.MaxInlinePayloadBytes;

    public async Task<EnqueueJobsResponse> HandleAsync(EnqueueJobsCommand command, CancellationToken ct)
    {
        var requests = command.Requests;
        if (StepContext.RequireEnqueueTransaction(session, command.Transaction) is not null && requests is not null)
        {
            foreach (var request in requests)
            {
                StepContext.Enqueue(session, command.Transaction, request?.ParentJobId, wakeup);
            }
        }
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Count == 0)
        {
            return new EnqueueJobsResponse([]);
        }

        if (command.ParentFence is { } fence)
        {
            for (var i = 0; i < requests.Count; i++)
            {
                if (requests[i].ParentJobId != fence.JobId)
                {
                    throw new ArgumentException(
                        $"Fenced enqueue batch request at index {i} must target parent job {fence.JobId}.",
                        nameof(command)
                    );
                }
            }
        }

        // One row dispatches to the scalar path; the outcomes are contractually identical.
        if (requests.Count == 1)
        {
            return new EnqueueJobsResponse([
                await enqueueJob.HandleAsync(
                    new EnqueueJobCommand(requests[0], command.Transaction, JobRef: command.JobRefs?[0], ParentFence: command.ParentFence),
                    ct
                ),
            ]);
        }

        var (prepared, rows) = Prepare(requests, _maxInlinePayloadBytes);

        // The public ref is allocated here, never by the database, unless the caller gives it; the routine writes it onto
        // the inserted row and echoes it back, or returns the existing ref of a deduplicated row.
        var jobRefs = new Guid[rows.Length];
        for (var i = 0; i < jobRefs.Length; i++)
        {
            jobRefs[i] = command.JobRefs?[i] ?? JobRef.New().Value;
        }

        using var span = JobTrace.StartEnqueue(rows, byParent: command.ParentFence is not null, session.LedgerName);
        try
        {
            return await WritePreparedAsync(prepared, rows, jobRefs, command.Transaction, command.ParentFence, ct);
        }
        catch (Exception ex) when (span is not null)
        {
            JobTrace.Fail(span, ex);
            throw;
        }
    }

    /// <summary>
    /// Writes already-prepared, deduplication-checked rows without running <see cref="Prepare"/> a second time.
    /// </summary>
    internal Task<EnqueueJobsResponse> HandlePreparedAsync(
        EnqueueJobRequest[] prepared,
        JobEnqueueValues[] rows,
        Guid[] jobRefs,
        CancellationToken ct
    ) => WritePreparedAsync(prepared, rows, jobRefs, transaction: null, parentFence: null, ct);

    private async Task<EnqueueJobsResponse> WritePreparedAsync(
        EnqueueJobRequest[] prepared,
        JobEnqueueValues[] rows,
        Guid[] jobRefs,
        DbTransaction? transaction,
        ExecutionFence? parentFence,
        CancellationToken ct
    )
    {
        var outcomeRows = await JobEnqueue.ExecuteAsync(() => InsertAsync(rows, jobRefs, transaction, parentFence, ct));
        if (outcomeRows.Count != rows.Length)
        {
            throw new InvalidOperationException(
                $"Enqueue batch returned {outcomeRows.Count} outcomes for {rows.Length} input rows. "
                    + "The enqueue_jobs routine must produce exactly one outcome per input ordinal."
            );
        }

        var outcomes = new EnqueueJobResponse[rows.Length];
        foreach (var row in outcomeRows)
        {
            outcomes[row.Ordinal] = new EnqueueJobResponse(row.JobId, row.JobRef, row.Action);
        }

        if (transaction is null)
        {
            await WakeNamespacesAsync(prepared, outcomes, ct);
        }

        return new EnqueueJobsResponse(outcomes);
    }

    /// <summary>
    /// One <c>enqueue_jobs</c> call, through <paramref name="transaction"/> when it is set, under
    /// <paramref name="parentFence"/> when a running handler starts a child batch; the refs align with the rows by
    /// position and each outcome carries its input ordinal.
    /// </summary>
    internal Task<IReadOnlyList<EnqueueJobsRow>> InsertAsync(
        IReadOnlyList<JobEnqueueValues> rows,
        IReadOnlyList<Guid> jobRefs,
        DbTransaction? transaction,
        ExecutionFence? parentFence,
        CancellationToken ct
    )
    {
        var command = new StoreCommand("EnqueueJobs");
        var map = DbProjectionResolver.Resolve<EnqueueJobsRow>(session.LedgerName);
        return transaction is null
            ? session.ExecuteAsync(command, Bind, map, ct)
            : session.ExecuteInTransactionAsync(transaction, command, Bind, map, ct);

        // Bound after the dialect's batch parameters, as the routine's two last arguments.
        void Bind(DbCommand cmd)
        {
            session.Dialect.BindEnqueueJobs(cmd, rows, jobRefs, session.Schema);
            cmd.Add(session.Dialect, ActaSchema.Sql.ParentExecutionNumber, parentFence?.ExecutionNumber);
            cmd.Add(session.Dialect, ActaSchema.Sql.ParentWorkerId, parentFence?.WorkerId);
        }
    }

    /// <summary>Prepares every row against the batch limits, then rejects same-batch duplicate keys.</summary>
    private static (EnqueueJobRequest[] Prepared, JobEnqueueValues[] Rows) Prepare(
        IReadOnlyList<EnqueueJobRequest> requests,
        int maxInlinePayloadBytes
    )
    {
        if (requests.Count > MaxRows)
        {
            throw new ArgumentException(
                $"Enqueue batch size {requests.Count} exceeds the {MaxRows}-row limit. Split the batch caller-side and retry.",
                nameof(requests)
            );
        }

        var prepared = new EnqueueJobRequest[requests.Count];
        var rows = new JobEnqueueValues[requests.Count];
        long payloadBytes = 0;
        for (var i = 0; i < requests.Count; i++)
        {
            (prepared[i], rows[i]) = JobEnqueue.Prepare(requests[i], $"jobs[{i}]", maxInlinePayloadBytes);
            payloadBytes += rows[i].Input.Data.Length;
        }

        if (payloadBytes > MaxPayloadBytes)
        {
            throw new ArgumentException(
                $"Enqueue batch carries {payloadBytes} payload bytes, over the {MaxPayloadBytes}-byte limit. "
                    + "Split the batch caller-side and retry.",
                nameof(requests)
            );
        }

        ValidateIdempotencyKeyUniqueness(rows);
        return (prepared, rows);
    }

    /// <summary>
    /// One wake per distinct namespace; a due-now row's WorkAvailable outranks a delayed row's HorizonChanged for
    /// the same namespace (the wake itself is identical; the reason is metrics-only).
    /// </summary>
    private async ValueTask WakeNamespacesAsync(EnqueueJobRequest[] requests, EnqueueJobResponse[] outcomes, CancellationToken ct)
    {
        Dictionary<string, WorkerWakeupReason>? wakes = null;
        for (var i = 0; i < outcomes.Length; i++)
        {
            var request = requests[i];
            if (JobEnqueue.WakeReason(request, outcomes[i].Action) is { } reason)
            {
                wakes ??= new Dictionary<string, WorkerWakeupReason>(StringComparer.Ordinal);
                if (!wakes.TryGetValue(request.JobNamespace, out var existing) || existing != WorkerWakeupReason.WorkAvailable)
                {
                    wakes[request.JobNamespace] = reason;
                }
            }
        }

        if (wakes is null)
        {
            return;
        }

        foreach (var (ns, reason) in wakes)
        {
            await wakeup.WakeAsync(WorkerWakeupChannel.WorkerNamespace(ns), reason, ct);
        }
    }

    /// <summary>
    /// Same-batch duplicate keys never reach the routine's dedup, which matches only rows already in the table,
    /// and the providers diverge on them (SQL Server trips the unique index, PostgreSQL skips one row), so they
    /// are rejected before any SQL. The scope mirrors the unique indexes: per namespace for roots, per parent for children.
    /// </summary>
    internal static void ValidateIdempotencyKeyUniqueness(IReadOnlyList<JobEnqueueValues> rows)
    {
        if (rows.Count < 2)
        {
            return;
        }

        var seen = new Dictionary<string, int>(rows.Count, StringComparer.Ordinal);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var idempotencyKey = row.IdempotencyKey;
            if (idempotencyKey is null)
            {
                continue;
            }

            var scope = row.ParentJobId is { } parentId
                ? $"child:{parentId.ToString(CultureInfo.InvariantCulture)}"
                : $"root:{row.NamespaceName}";
            var composite = scope + "\0" + idempotencyKey;

            if (seen.TryGetValue(composite, out var firstOrdinal))
            {
                throw row.ParentJobId is { } duplicateParentId
                    ? DuplicateIdempotencyKeyInBatchException.ForChild(duplicateParentId, idempotencyKey, firstOrdinal, i)
                    : DuplicateIdempotencyKeyInBatchException.ForRoot(row.NamespaceName, idempotencyKey, firstOrdinal, i);
            }

            seen.Add(composite, i);
        }
    }
}

/// <summary>One (ordinal, id, ref, action) row of the <c>enqueue_jobs</c> routine, one per input ordinal.</summary>
[DbProjection]
internal readonly struct EnqueueJobsRow
{
    public readonly int Ordinal;
    public readonly long JobId;
    public readonly JobRef JobRef;
    public readonly EnqueueJobAction Action;

    public EnqueueJobsRow(int Ordinal, long JobId, JobRef JobRef, EnqueueJobAction Action)
    {
        this.Ordinal = Ordinal;
        this.JobId = JobId;
        this.JobRef = JobRef;
        this.Action = Action;
    }
}
