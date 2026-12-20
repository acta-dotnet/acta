using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace Acta;

/// <summary>
/// Writes each execution's completion: the one-shot retry budget and its Strict deadline guard, the
/// <c>complete_executions</c> row for each completion shape (including the recurring-completion outcome math), the
/// write, repeated until it lands, and the wakes and follow-ups its final state calls for. Its loop takes what the
/// executors completed and writes them together in one <c>complete_executions</c> call, so an executor is free as soon
/// as its completion is built, while the entry stays held, and renewed, until the write commits. A second call writes
/// beside the loop's while a full batch waits behind it (<see cref="WriteSecondAsync"/>).
/// </summary>
internal sealed partial class WorkerFinalizer(
    ExecutionOperations execution,
    JobsOperations jobs,
    WorkerWakeupPublisher wakeupPublisher,
    JobsOptions options,
    WorkerContext context,
    InFlightJobRegistry registry,
    ILogger log,
    ActaMetrics? metrics
)
{
    // One second doubling to a thirty-second ceiling, on the runtime's one retry curve: a dropped
    // connection costs almost nothing, and a failover measured in minutes is ridden out without
    // hammering the provider that is coming back. A quarter of jitter keeps a fleet whose writes failed
    // together from coming back in lockstep.
    private static readonly Backoff RepeatBackoff = Backoff.Exponential(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30)).WithJitter(0.25);

    // Warning while a blip is still the likely story, Error once the failure has outlived one.
    private const int WarningTries = 3;

    // Re-arm delay for a claim handed back unrun, in whole seconds (the store verb's unit).
    // SafetyPollInterval is the right unit for it: the option is documented as the bound on how long
    // a Ready row waits to be found by a process this one shares no wakeup transport with, and a
    // process that carries the missing handler is exactly who has to pick this job up. Validation
    // keeps it at or above one second, so the delay never rounds to zero.
    private readonly int _handBackDelaySeconds = (int)Math.Ceiling(options.Advanced.SafetyPollInterval.TotalSeconds);

    /// <summary>The most completions one call writes; commit cost flattens well before this.</summary>
    public const int MaxBatch = 128;

    /// <summary>
    /// The most result bytes one call carries, so a batch of large results never makes one huge transaction; a single
    /// result past it is written alone.
    /// </summary>
    public const int MaxBatchBytes = 4 * 1024 * 1024;

    /// <summary>
    /// How many times a batch is tried before each of its rows is written alone, so a row the database keeps refusing
    /// holds only itself: the others land, and it repeats alone until it lands or the worker stops.
    /// </summary>
    internal const int BatchTries = 3;

    /// <summary>The first delay between repeated writes; null keeps the one-second curve. Tests set zero.</summary>
    internal TimeSpan? RepeatFirstDelay { get; init; }

    // Rows still failing alone after BatchTries, each repeating apart from the loop so it holds only itself. The bound
    // is the most executors the worker may run: past it the loop repeats in place, so a failure that refuses every
    // completion still stops intake (docs/known-limitations.md, the completion backpressure).
    private readonly ConcurrentDictionary<InFlightJob, Task> _apart = new();
    private readonly int _apartLimit = options.MaxConcurrentExecutors;

    // Descendant cancels the loop started and did not wait for; a drain waits for them.
    private readonly List<Task> _cancels = [];

    private readonly ActaLog.NonThrowingLogger _log = new(log);
    private readonly WorkerWakeupChannel _namespaceChannel = WorkerWakeupChannel.WorkerNamespace(context.WorkerRegistration.NamespaceName);
    private readonly WorkerWakeupChannel _admissionChannel = WorkerWakeupChannel.Admission(context.WorkerRegistration.NamespaceName);

    private int WorkerId => context.Worker.WorkerId;

    /// <summary>
    /// The worker's finalizer loop: finalizes each completion together with whatever else is already waiting in
    /// the channel (0ms linger on lone completions; one timer-free yield during bursts to coalesce ready continuations),
    /// until the channel is completed and empty.
    /// </summary>
    public async Task RunLoopAsync(CancellationToken hostCt)
    {
        var reader = registry.Completed.Reader;
        var batch = new List<InFlightJob>(MaxBatch);
        var prevBatchCount = 0;
        try
        {
            await foreach (var first in reader.ReadAllAsync(hostCt))
            {
                // An entry held out of a full batch starts the next one here, before the channel is read again, so the
                // channel completing behind it cannot drop it.
                for (InFlightJob? start = first; start is not null; )
                {
                    var (bytes, held) = TakeBatch(start, reader, batch);
                    if (batch.Count == MaxBatch && _second.IsCompleted && reader.Count >= MaxBatch)
                    {
                        _second = WriteSecondAsync(reader, hostCt);
                    }
                    if (
                        (batch.Count >= 2 || prevBatchCount >= 4)
                        && held is null
                        && batch.Count < MaxBatch
                        && bytes < MaxBatchBytes
                        && !reader.Completion.IsCompleted
                    )
                    {
                        await Task.Yield();
                        (_, held) = DrainReady(reader, batch, bytes);
                    }
                    start = held;
                    prevBatchCount = batch.Count;
                    await WriteBatchAsync(batch, hostCt);
                }
            }
        }
        catch (OperationCanceledException) when (hostCt.IsCancellationRequested)
        {
            // A hard stop: completions still queued re-run after recovery, as an interrupted write does. Entries already
            // popped into batch plus anything still in the channel log and clear here.
            DrainUnwritten(batch, reader);
        }

        // A drain ends once the rows repeating apart land and the descendant cancels finish; a hard stop ends them. The
        // second call goes first, since it sets rows apart as the loop does, and the rows go before the cancels, since
        // a row that lands apart can start a cancel of its own.
        await _second;
        await Task.WhenAll(_apart.Values);
        Task[] cancels;
        lock (_cancels)
        {
            cancels = [.. _cancels];
        }
        await Task.WhenAll(cancels);
    }

    /// <summary>Writes <paramref name="batch"/> and empties it. A write that faults is logged, and its rows fall to recovery.</summary>
    private async Task WriteBatchAsync(List<InFlightJob> batch, CancellationToken hostCt)
    {
        try
        {
            await FinalizeAsync(batch, hostCt);
            metrics?.RecordCompletionBatch(context.WorkerRegistration.NamespaceName, batch.Count);
        }
        catch (Exception ex)
        {
            // On a hard stop the rows fall to recovery, and the write's own failure is not a fault.
            if (!hostCt.IsCancellationRequested && _log.IsEnabled(LogLevel.Error))
            {
                ActaLog.FinalizerFaulted(_log, ex, $"{batch.Count} completions");
            }
        }
        finally
        {
            batch.Clear();
        }
    }

    /// <summary>Writes <paramref name="entry"/>'s completion on its own and removes the entry.</summary>
    public async Task<RunOnceStatus> FinalizeAsync(InFlightJob entry, CancellationToken hostCt)
    {
        try
        {
            return await FinalizeAloneAsync(Plan(entry), apart: false, hostCt);
        }
        finally
        {
            registry.Remove(entry);
        }
    }

    /// <summary>
    /// The loop's write: the completions in one call, each answer landed, and every entry removed. A batch still failing
    /// after <see cref="BatchTries"/> tries is written row by row, each row landed and removed as soon as it commits, and
    /// a row still failing alone after as many tries repeats apart from the loop. A job whose
    /// plan throws is logged and not written: its row stays Executing, and recovery reclaims it after its lease expires.
    /// </summary>
    private async Task FinalizeAsync(List<InFlightJob> entries, CancellationToken hostCt)
    {
        try
        {
            if (entries.Count == 1)
            {
                await FinalizeAloneAsync(Plan(entries[0]), apart: true, hostCt);
                return;
            }

            var writes = new List<PlannedWrite>(entries.Count);
            for (var i = 0; i < entries.Count; i++)
            {
                // A job whose plan throws is left to recovery alone, as a batch of one is, and the rest are written.
                try
                {
                    writes.Add(Plan(entries[i]));
                }
                catch (Exception ex)
                {
                    if (_log.IsEnabled(LogLevel.Error))
                    {
                        ActaLog.FinalizerFaulted(_log, ex, $"the completion of job {entries[i].Claim.JobRef}");
                    }
                }
            }
            if (writes.Count == 0)
            {
                return;
            }

            // Job id order, the order complete_executions locks the rows in on PostgreSQL, CockroachDB and YugabyteDB.
            writes.Sort(static (a, b) => a.Row.JobId.CompareTo(b.Row.JobId));

            CompleteExecutionsResponse? answer = null;
            try
            {
                answer = await RepeatAsync(
                    token => CompleteAsync(writes, token),
                    _log,
                    writes[0].Entry.Claim.JobRef,
                    hostCt,
                    metrics,
                    RepeatFirstDelay,
                    BatchTries
                );
            }
            catch (Exception ex) when (!hostCt.IsCancellationRequested)
            {
                if (_log.IsEnabled(LogLevel.Error))
                {
                    ActaLog.CompletionBatchFailing(_log, ex, $"{writes.Count} completions");
                }
            }
            if (answer is null)
            {
                var alone = new Task[writes.Count];
                for (var i = 0; i < writes.Count; i++)
                {
                    alone[i] = FinalizeAloneAsync(writes[i], apart: true, hostCt);
                }
                await Task.WhenAll(alone);
                return;
            }

            var byKey = IndexRowsIfUnordered(writes, answer.Rows);
            for (var i = 0; i < writes.Count; i++)
            {
                var row = byKey is null ? answer.Rows[i] : byKey[writes[i].Entry.Key];
                await LandAsync(writes[i], row, apart: true, hostCt);
            }
        }
        finally
        {
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (!_apart.ContainsKey(entry))
                {
                    registry.Remove(entry);
                }
            }
        }
    }

    /// <summary>
    /// Writes one row alone until it lands. With <paramref name="apart"/>, a row still failing after
    /// <see cref="BatchTries"/> tries repeats apart while there is room, and answers NothingClaimed for now.
    /// </summary>
    private async Task<RunOnceStatus> FinalizeAloneAsync(PlannedWrite write, bool apart, CancellationToken hostCt)
    {
        if (apart)
        {
            try
            {
                return await WriteAloneAsync(write, BatchTries, apart, hostCt);
            }
            catch (Exception ex) when (!hostCt.IsCancellationRequested)
            {
                if (SetApart(write, ex, hostCt))
                {
                    return RunOnceStatus.NothingClaimed;
                }
            }
        }
        return await WriteAloneAsync(write, int.MaxValue, apart, hostCt);
    }

    /// <summary>Starts <paramref name="write"/>'s repeat apart, unless as many rows as the bound already repeat apart.</summary>
    private bool SetApart(PlannedWrite write, Exception ex, CancellationToken hostCt)
    {
        lock (_apart)
        {
            if (_apart.Count >= _apartLimit)
            {
                return false;
            }
            _apart[write.Entry] = RepeatApartAsync(write, hostCt);
        }
        ActaLog.CompletionFailingAlone(_log, ex, write.Entry.Claim.JobRef.ToString());
        return true;
    }

    private async Task RepeatApartAsync(PlannedWrite write, CancellationToken hostCt)
    {
        // Yields first, so the repeat never runs under SetApart's lock; taking the lock to leave the set waits for the add.
        await Task.Yield();
        try
        {
            await WriteAloneAsync(write, int.MaxValue, apart: true, hostCt);
        }
        catch (Exception) when (hostCt.IsCancellationRequested)
        {
            // A hard stop: the row falls to recovery, as an interrupted write does.
        }
        finally
        {
            lock (_apart)
            {
                _apart.TryRemove(write.Entry, out _);
            }
            registry.Remove(write.Entry);
        }
    }

    /// <summary>Writes one row alone until it lands or <paramref name="tries"/> run out, then lands its answer and removes its entry.</summary>
    private async Task<RunOnceStatus> WriteAloneAsync(PlannedWrite write, int tries, bool apart, CancellationToken hostCt)
    {
        var answer = await RepeatAsync(
            token => execution.CompleteExecutionsAsync(new CompleteExecutionsCommand(WorkerId, [write.Row]), token),
            _log,
            write.Entry.Claim.JobRef,
            hostCt,
            metrics,
            RepeatFirstDelay,
            tries
        );
        var status = await LandAsync(write, answer.Rows[0], apart, hostCt);
        registry.Remove(write.Entry);
        return status;
    }

    private Task<CompleteExecutionsResponse> CompleteAsync(List<PlannedWrite> writes, CancellationToken ct)
    {
        var rows = new CompleteExecutionsValues[writes.Count];
        for (var i = 0; i < writes.Count; i++)
        {
            rows[i] = writes[i].Row;
        }
        return execution.CompleteExecutionsAsync(new CompleteExecutionsCommand(WorkerId, rows), ct);
    }

    /// <summary>
    /// Plans <paramref name="entry"/>'s write and the status it reports once the write lands, then logs a handler's
    /// exception with what that write does with it. A job whose definition is retired never runs again, so a landing that
    /// would leave it runnable (a re-arm or a hand-back) lands Cancelled instead. A landing that ends or holds the job
    /// stays as the handler made it, and so does a slot's return to Idle: an Idle slot is inert while its definition is
    /// retired, and ready to fire when a build registers it again.
    /// </summary>
    private PlannedWrite Plan(InFlightJob entry)
    {
        var planned = PlanCompletion(entry);
        if (
            planned.Row.RescheduleEventCode is not null
            && context.RetentionSecondsByRetiredDefinitionId.TryGetValue(entry.Claim.DefinitionId, out var retentionSeconds)
        )
        {
            var retired = new ExecutionCompletion(CompletionKind.Cancelled)
            {
                Reason = EventReason.DefinitionRetired,
                ReasonMessage = "The job's definition is retired, so the job does not run again.",
                HandlerStatusCode = JobStatus.Cancelled,
                DurationMs = planned.Completion.DurationMs,
            };
            planned = new(entry, retired, Retire(entry.Claim, retired, retentionSeconds), RunOnceStatus.Cancelled);
        }

        // Logged here, not where the handler threw: the deadline guard and the retirement can change what lands.
        LogHandlerThrew(entry, planned);
        return planned;
    }

    /// <summary>
    /// Logs the failure line of <paramref name="entry"/>'s completion, which the worker stopped before planning its
    /// write: the row stays Executing, and recovery reclaims the job after its lease expires.
    /// </summary>
    public void LogUnwritten(InFlightJob entry) => LogHandlerThrew(entry, write: null);

    /// <summary>
    /// The handler's failure warning, one per failed attempt: the job by its ref, the exception, and what
    /// <paramref name="write"/> does with the failure, or, with no write planned, that recovery reclaims the job. A retry's
    /// warning names the exception and a Debug line carries its stack. The finalizer runs outside the attempt's log scope,
    /// so the line opens it again.
    /// </summary>
    private void LogHandlerThrew(InFlightJob entry, PlannedWrite? write)
    {
        if (entry.Completion?.HandlerException is not { } thrown || !_log.IsEnabled(LogLevel.Warning))
        {
            return;
        }

        var job = entry.Claim;
        var descriptor = entry.Descriptor!;
        var jobRef = job.JobRef.ToString();
        using var scope = ActaLog.BeginJobScope(
            _log,
            job.JobId,
            jobRef,
            descriptor.JobName,
            context.WorkerRegistration.NamespaceName,
            job.ExecutionNumber,
            WorkerId,
            job.CorrelationKey,
            job.JobRef.Ledger
        );
        var attempt = $"{NextFailureCount(job.FailureCount)} of {descriptor.MaxAttempts}";
        if (write is not { } planned)
        {
            ActaLog.HandlerThrewUnwritten(_log, thrown, descriptor.JobName, jobRef, attempt);
            return;
        }

        if (planned.Row.RescheduleDelaySeconds is { } delaySeconds)
        {
            // The message as the attempt read it: an exception can format its message from what the attempt has disposed.
            var detail = $"{attempt}, {thrown.GetType().Name}: {entry.Completion.ReasonMessage}";
            ActaLog.HandlerThrewRetrying(_log, descriptor.JobName, jobRef, detail, delaySeconds * 1000L);
            ActaLog.HandlerThrewRetryingStack(_log, thrown, descriptor.JobName, jobRef, attempt);
            return;
        }

        var why = planned.Completion.Reason switch
        {
            EventReason.DefinitionRetired => "the job's definition is retired, so the job is cancelled",
            EventReason.DeadlineExceeded => "a retry would pass the job's deadline, so the job is cancelled",
            EventReason.NonRetryableException or EventReason.WaitTimedOut when planned.Row.FinalStatus == JobStatus.Idle =>
                $"{thrown.GetType().Name} is never retried, so the firing failed and the job is idle until its next firing",
            EventReason.NonRetryableException or EventReason.WaitTimedOut =>
                $"{thrown.GetType().Name} is never retried, so the job failed for good",
            _ when planned.Row.FinalStatus == JobStatus.Idle =>
                $"attempt {attempt} spent the firing's budget, so the job is idle until its next firing",
            _ => $"attempt {attempt} spent the budget, so the job failed for good",
        };
        ActaLog.HandlerThrewFinal(_log, thrown, descriptor.JobName, jobRef, why);
    }

    /// <summary>Plans <paramref name="entry"/>'s write as its completion stands.</summary>
    private PlannedWrite PlanCompletion(InFlightJob entry)
    {
        var job = entry.Claim;
        var completion = entry.Completion!;
        if (entry.Descriptor is not { } descriptor)
        {
            return new(entry, completion, HandBack(job, completion), RunOnceStatus.Bounced);
        }

        (int Attempted, int DelaySeconds, bool InBudget) retry =
            completion.Outcome == CompletionKind.Failed && IsRetryable(completion.Reason)
                ? (entry.Context?.FailureRetry ?? PlanFailureRetry(descriptor, job))
                : (0, 0, false);

        // Deadline reschedule guard (Strict): if the next retry would land after the deadline,
        // terminate Cancelled+JobDeadlineExceeded via the handler status instead of re-arming.
        // Budget is left untouched; the handler-status shape handles completion.
        if (retry.InBudget && RetryPassesDeadline(descriptor, entry.Context?.TimeUntilDeadline, retry.DelaySeconds))
        {
            completion = completion with
            {
                Outcome = CompletionKind.Cancelled,
                Reason = EventReason.DeadlineExceeded,
                ReasonMessage = "Next retry would exceed the job deadline.",
                HandlerStatusCode = JobStatus.Cancelled,
            };
        }

        var status = completion.Outcome switch
        {
            CompletionKind.Succeeded => RunOnceStatus.Succeeded,
            CompletionKind.Cancelled => RunOnceStatus.Cancelled,
            // A failed attempt that re-armed for another try: the row is Ready with backoff, not terminal Failed.
            CompletionKind.Failed when retry.InBudget => RunOnceStatus.Retrying,
            CompletionKind.Failed => RunOnceStatus.Failed,
            CompletionKind.Suspended => RunOnceStatus.Suspended,
            CompletionKind.Paused => RunOnceStatus.Paused,
            CompletionKind.Rescheduled when completion.Reason == EventReason.HandlerRescheduled => RunOnceStatus.Rescheduled,
            CompletionKind.Rescheduled => RunOnceStatus.Bounced,
            _ => RunOnceStatus.Failed,
        };
        // What the write stamps, retention and the alert flag, follows the definition as the worker holds it now, which
        // the heartbeat re-overlays; the retry plan above keeps the descriptor the attempt started with.
        var current = context.DescriptorByDefinitionId.TryGetValue(job.DefinitionId, out var held) ? held : descriptor;
        return new(entry, completion, BuildCommand(current, job, completion, retry), status);
    }

    /// <summary>
    /// What follows <paramref name="write"/>'s answer: only the wakes when the row no longer matched (NotOwner,
    /// AlreadyTerminal), since the entry can outlive its lease while it waits; otherwise the wakes, descendant cancel,
    /// and metric its final state calls for, none of them for a hand-back, since every claim loop re-polls within its
    /// delay. A retirement cancels no descendants, as the retire itself does not. With <paramref name="apart"/> the
    /// descendant cancel runs off the caller.
    /// </summary>
    private async Task<RunOnceStatus> LandAsync(PlannedWrite write, CompleteExecutionsRow complete, bool apart, CancellationToken hostCt)
    {
        var entry = write.Entry;
        var completion = write.Completion;
        var status = write.Status;
        var job = entry.Claim;
        var ns = context.WorkerRegistration.NamespaceName;
        var landed = complete.Action == CompleteExecutionsAction.Completed;
        var retired = completion.Reason == EventReason.DefinitionRetired;
        if (!landed)
        {
            // An external cancel, cascade, or stolen lease moved the row out of execution, or a first try
            // committed and lost its answer, so the compare-and-swap completed no work. The answer still carries
            // the row's state, so its wakes go out: a lost answer sent none, and one for a moved row costs a poll.
            if (_log.IsEnabled(LogLevel.Information))
            {
                var action = complete.Action.ToString();
                var jobRef = job.JobRef.ToString();
                ActaLog.CompletionSkipped(_log, ns, jobRef, action);
            }

            // A retry never cancels a job: one cancelled meanwhile takes back the retry its failure line announced.
            if (completion.HandlerException is not null && write.Row.RescheduleDelaySeconds is not null && complete.IsCancelled)
            {
                ActaLog.RetryTakenBack(_log, entry.Descriptor!.JobName, job.JobRef.ToString());
            }
        }

        if (entry.Descriptor is not null || retired)
        {
            try
            {
                // The completion has already committed: finish post-commit wakes even if hostCt cancels mid-batch.
                await WakeAsync(complete, job, CancellationToken.None);

                // Handler cancel: cancel the descendant subtree as follow-up transactions (the completion
                // above already raised this job's own latch in-routine). A first try that committed and lost its
                // answer reads back Cancelled, and the walk is idempotent, so it runs then too; a crash before the
                // walk leaves the descendants to an operator cancel of this job, which walks them again.
                if (completion.HandlerStatusCode == JobStatus.Cancelled && !retired && (landed || complete.IsCancelled))
                {
                    if (apart)
                    {
                        CancelDescendantsApart(job, hostCt);
                    }
                    else
                    {
                        await WalkDescendantsAsync(job, hostCt);
                    }
                }

                // The reason tag is the attempt's EventReason kebab (null on a plain success).
                if (landed && entry.Descriptor is { } descriptor)
                {
                    metrics?.RecordExecution(ns, descriptor.JobName, OutcomeTag(completion), completion.Reason, completion.DurationMs);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !hostCt.IsCancellationRequested)
            {
                ActaLog.FollowUpsFailed(_log, ex, job.JobRef.ToString());
            }
        }

        return landed ? status : RunOnceStatus.NothingClaimed;
    }

    /// <summary>
    /// Cancels <paramref name="job"/>'s descendants off the loop, since a subtree is one transaction per descendant
    /// and the completions behind it would wait; a drain waits for it.
    /// </summary>
    private void CancelDescendantsApart(ClaimedJob job, CancellationToken hostCt)
    {
        lock (_cancels)
        {
            _cancels.RemoveAll(cancel => cancel.IsCompleted);
            _cancels.Add(CancelDescendantsAsync(job, hostCt));
        }
    }

    private async Task CancelDescendantsAsync(ClaimedJob job, CancellationToken hostCt)
    {
        await Task.Yield();
        try
        {
            await WalkDescendantsAsync(job, hostCt);
        }
        catch (Exception) when (hostCt.IsCancellationRequested)
        {
            // The walk repeats until it finishes, so only a hard stop ends it early; the rest run until an
            // operator cancels the job again.
        }
    }

    /// <summary>
    /// Walks <paramref name="job"/>'s descendants, running a walk that fails again from the root until one finishes or
    /// the worker stops: nothing else cancels the rest of a tree whose root its own handler cancelled.
    /// </summary>
    private async Task WalkDescendantsAsync(ClaimedJob job, CancellationToken hostCt) =>
        await RepeatAsync(
            async token =>
            {
                await jobs.CancelDescendantsAsync(job.JobId, token);
                return true;
            },
            _log,
            job.JobRef,
            hostCt,
            firstDelay: RepeatFirstDelay
        );

    /// <summary>
    /// Repeats a write an execution cannot afford to lose until it lands or the worker stops: an abandoned completion
    /// leaves the row Executing until its lease lapses, and recovery then charges a failure and runs the job again.
    /// The write is a compare-and-swap, so repeating is safe, and every failure is repeated, since a defect that loops
    /// loudly costs less than a finished execution charged and run twice. The token bounds only the waits between tries;
    /// <paramref name="tries"/> bounds the tries for a caller with a fallback, and the last failure is rethrown. Callers
    /// pass their <see cref="ActaLog.NonThrowingLogger"/>, so a log sink that throws never ends the repeat.
    /// </summary>
    internal static async Task<T> RepeatAsync<T>(
        Func<CancellationToken, Task<T>> write,
        ILogger log,
        JobRef jobRef,
        CancellationToken ct,
        ActaMetrics? metrics = null,
        TimeSpan? firstDelay = null,
        int tries = int.MaxValue
    )
    {
        // A zero first delay is the test seam: the curve stays at zero however many tries it takes.
        var backoff = firstDelay is { } first
            ? Backoff.Exponential(first, first > RepeatBackoff.MaxDelay ? first : RepeatBackoff.MaxDelay).WithJitter(0)
            : RepeatBackoff;
        var counted = false;
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return await write(ct);
                }
                // A cancelled token is the only exit that is not a landed write: the worker is stopping,
                // so whatever the write threw propagates as it is and the row falls to recovery.
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    if (attempt >= tries)
                    {
                        throw;
                    }

                    var delay = TimeSpan.FromSeconds(BackoffSchedule.ComputeDelaySeconds(attempt, backoff));
                    if (!counted)
                    {
                        counted = true;
                        metrics?.RecordUnsettledCompletion(1);
                    }
                    var level = attempt <= WarningTries ? LogLevel.Warning : LogLevel.Error;
                    if (log.IsEnabled(level))
                    {
                        var detail = $"try {attempt}";
                        var jobRefText = jobRef.ToString();
                        ActaLog.DatabaseCallRetrying(log, level, ex, jobRefText, detail, (long)delay.TotalMilliseconds);
                    }

                    try
                    {
                        await Task.Delay(delay, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        // Stopped mid-wait: report the write's own failure, not the stop. The stop says why
                        // the repeat ended; the failure says why the row is still Executing.
                        ExceptionDispatchInfo.Capture(ex).Throw();
                    }
                }
            }
        }
        finally
        {
            if (counted)
            {
                metrics?.RecordUnsettledCompletion(-1);
            }
        }
    }
}
