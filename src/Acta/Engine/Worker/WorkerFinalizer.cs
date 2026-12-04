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
/// as its completion is built, while the entry stays held, and renewed, until the write commits.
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
    private readonly int _handBackDelaySeconds = (int)Math.Ceiling(options.SafetyPollInterval.TotalSeconds);

    /// <summary>The most completions one call writes; commit cost flattens well before this.</summary>
    public const int MaxBatch = 128;

    /// <summary>
    /// The most result bytes one call carries, so a batch of large results never makes one huge transaction; a single
    /// result past it is written alone.
    /// </summary>
    public const int MaxBatchBytes = 4 * 1024 * 1024;

    /// <summary>
    /// How long a batch that found a backlog waits for more before it is written. Without the wait a batch holds only
    /// what arrived during the previous write, a handful of rows at any rate; with it the cap fills at a few thousand
    /// completions a second, which halves the commits per job. A lone completion never waits: the window opens only
    /// when the first read already found more than one waiting.
    /// </summary>
    public static readonly TimeSpan BatchWindow = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// How many times a batch is tried before each of its rows is written alone, so a row the database keeps refusing
    /// holds only itself: the others land, and it repeats alone until it lands or the worker stops.
    /// </summary>
    internal const int BatchTries = 3;

    /// <summary>The first delay between repeated writes; null keeps the one-second curve. Tests set zero.</summary>
    internal TimeSpan? RepeatFirstDelay { get; init; }

    // Rows still failing alone after BatchTries, each repeating apart from the loop so it holds only itself. The bound
    // is the executor count: past it the loop repeats in place, so a failure that refuses every completion still stops
    // intake (docs/known-limitations.md, the completion backpressure).
    private readonly ConcurrentDictionary<InFlightJob, Task> _apart = new();
    private readonly int _apartLimit = options.MaxConcurrentExecutors;

    // Descendant cancels the loop started and did not wait for; a drain waits for them.
    private readonly List<Task> _cancels = [];

    private readonly ActaLog.NonThrowingLogger _log = new(log);

    private int WorkerId => context.Worker.WorkerId;

    /// <summary>
    /// The worker's one finalizer loop: finalizes each completion together with whatever else is already waiting,
    /// until the channel is completed and empty, so a batch forms only when the writes fall behind. A fault ends its batch.
    /// </summary>
    public async Task RunLoopAsync(CancellationToken hostCt)
    {
        var reader = registry.Completed.Reader;
        try
        {
            await foreach (var first in reader.ReadAllAsync(hostCt))
            {
                // An entry held out of a full batch starts the next one here, before the channel is read again, so the
                // channel completing behind it cannot drop it.
                for (InFlightJob? start = first; start is not null; )
                {
                    (var entries, start) = await TakeBatchAsync(start, reader);
                    try
                    {
                        await FinalizeAsync(entries, apart: true, hostCt);
                        metrics?.RecordCompletionBatch(context.WorkerRegistration.NamespaceName, entries.Count);
                    }
                    catch (Exception ex)
                    {
                        // On a hard stop the rows fall to recovery, and the write's own failure is not a fault.
                        if (!hostCt.IsCancellationRequested)
                        {
                            if (_log.IsEnabled(LogLevel.Error))
                            {
                                ActaLog.FinalizerFaulted(_log, ex, $"{entries.Count} completions");
                            }
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (hostCt.IsCancellationRequested)
        {
            // A hard stop: completions still queued re-run after recovery, as an interrupted write does. A wait that sees
            // the stop ends without reading what was queued behind the last read, so their failure lines are written here.
            while (reader.TryRead(out var unwritten))
            {
                LogUnwritten(unwritten);
            }
        }

        // A drain ends once the rows repeating apart land and the descendant cancels finish; a hard stop ends them. The
        // rows go first, since a row that lands apart can start a cancel of its own, and only the loop sets rows apart.
        await Task.WhenAll(_apart.Values);
        Task[] cancels;
        lock (_cancels)
        {
            cancels = [.. _cancels];
        }
        await Task.WhenAll(cancels);
    }

    /// <summary>
    /// The batch <paramref name="first"/> starts: what else is waiting, up to <see cref="MaxBatch"/> entries and
    /// <see cref="MaxBatchBytes"/> of results, and the entry held out because its result would take the batch past
    /// the bytes, which starts the next batch.
    /// </summary>
    private static async Task<(List<InFlightJob> Entries, InFlightJob? Held)> TakeBatchAsync(
        InFlightJob first,
        ChannelReader<InFlightJob> reader
    )
    {
        List<InFlightJob> entries = [first];
        var bytes = first.Completion!.Result.Length;
        using var window = new CancellationTokenSource(BatchWindow);
        while (entries.Count < MaxBatch && bytes < MaxBatchBytes)
        {
            if (!reader.TryRead(out var next))
            {
                if (entries.Count == 1 || !await WaitForNextAsync(reader, window.Token))
                {
                    break;
                }
                reader.TryRead(out next);
            }

            if (bytes + next!.Completion!.Result.Length > MaxBatchBytes)
            {
                return (entries, next);
            }
            entries.Add(next);
            bytes += next.Completion.Result.Length;
        }

        return (entries, null);
    }

    /// <summary>Waits for another completion until the window closes or the channel ends; false when nothing more comes.</summary>
    private static async Task<bool> WaitForNextAsync(ChannelReader<InFlightJob> reader, CancellationToken window)
    {
        try
        {
            return await reader.WaitToReadAsync(window);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Writes <paramref name="entry"/>'s completion on its own and removes the entry.</summary>
    public async Task<RunOnceStatus> FinalizeAsync(InFlightJob entry, CancellationToken hostCt) =>
        (await FinalizeAsync([entry], apart: false, hostCt))[0];

    /// <summary>
    /// Writes the completions in one call, lands each answer, and removes every entry. A batch still failing after
    /// <see cref="BatchTries"/> tries is written row by row, each row landed and removed as soon as it commits; with
    /// <paramref name="apart"/>, a row still failing alone after as many tries repeats apart from the caller.
    /// </summary>
    private async Task<RunOnceStatus[]> FinalizeAsync(List<InFlightJob> entries, bool apart, CancellationToken hostCt)
    {
        try
        {
            var writes = entries.Select(Plan).ToList();
            CompleteExecutionsResponse? answer = null;
            if (writes.Count > 1)
            {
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
            }
            if (answer is null)
            {
                return await Task.WhenAll(writes.Select(write => FinalizeAloneAsync(write, apart, hostCt)));
            }

            var rows = answer.Rows.ToDictionary(row => (row.JobId, row.ExecutionNumber));
            var statuses = new RunOnceStatus[writes.Count];
            for (var i = 0; i < writes.Count; i++)
            {
                statuses[i] = await LandAsync(writes[i], rows[writes[i].Entry.Key], apart, hostCt);
            }
            return statuses;
        }
        finally
        {
            foreach (var entry in entries.Where(entry => !_apart.ContainsKey(entry)))
            {
                registry.Remove(entry);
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
            token => CompleteAsync([write], token),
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

    private Task<CompleteExecutionsResponse> CompleteAsync(List<PlannedWrite> writes, CancellationToken ct) =>
        execution.CompleteExecutionsAsync(new CompleteExecutionsCommand(WorkerId, [.. writes.Select(write => write.Row)]), ct);

    /// <summary>
    /// Plans <paramref name="entry"/>'s write and the status it reports once the write lands, then logs a handler's
    /// exception with what that write does with it. A job whose definition is retired never runs again, so a landing that
    /// would leave it runnable (a re-arm or a hand-back) lands Cancelled instead. A slot's return to Idle stays: an Idle
    /// slot is inert while its definition is retired, and ready to fire when a build registers it again.
    /// </summary>
    private PlannedWrite Plan(InFlightJob entry)
    {
        var planned = PlanCompletion(entry);
        if (
            planned.Row is not { RescheduleEventCode: null, FinalStatus: null or JobStatusCode.Idle }
            && context.RetentionSecondsByRetiredDefinitionId.TryGetValue(entry.Claim.DefinitionId, out var retentionSeconds)
        )
        {
            var retired = new ExecutionCompletion(CompletionKind.Cancelled)
            {
                Reason = EventReason.DefinitionRetired,
                ReasonMessage = "The job's definition is retired, so the job does not run again.",
                HandlerStatusCode = JobStatusCode.Cancelled,
                DurationMs = planned.Completion.DurationMs,
            };
            planned = new(entry, retired, Retire(entry.Claim, retired, retentionSeconds), RunOnceStatus.Completed);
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
            var detail = $"{attempt}, {thrown.GetType().Name}: {thrown.Message}";
            ActaLog.HandlerThrewRetrying(_log, descriptor.JobName, jobRef, detail, delaySeconds * 1000L);
            ActaLog.HandlerThrewRetryingStack(_log, thrown, descriptor.JobName, jobRef, attempt);
            return;
        }

        var why = planned.Completion.Reason switch
        {
            EventReason.DefinitionRetired => "the job's definition is retired, so the job is cancelled",
            EventReason.DeadlineExceeded => "a retry would pass the job's deadline, so the job is cancelled",
            EventReason.NonRetryableException or EventReason.WaitTimedOut when planned.Row.FinalStatus == JobStatusCode.Idle =>
                $"{thrown.GetType().Name} is never retried, so the firing failed and the job is idle until its next firing",
            EventReason.NonRetryableException or EventReason.WaitTimedOut =>
                $"{thrown.GetType().Name} is never retried, so the job failed for good",
            _ when planned.Row.FinalStatus == JobStatusCode.Idle =>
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
            return new(entry, completion, HandBack(job, completion), RunOnceStatus.Rearmed);
        }

        var retry = PlanRetry(completion, entry.Context?.FailureRetry ?? PlanFailureRetry(descriptor, job));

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
                HandlerStatusCode = JobStatusCode.Cancelled,
            };
        }

        var status = completion.Outcome switch
        {
            // A failed one-shot that re-armed for another attempt: the row is Ready, not Failed.
            CompletionKind.Failed when retry.InBudget => RunOnceStatus.Rearmed,
            CompletionKind.Succeeded or CompletionKind.Cancelled => RunOnceStatus.Completed,
            CompletionKind.Rescheduled or CompletionKind.Suspended or CompletionKind.Paused => RunOnceStatus.Rearmed,
            _ => RunOnceStatus.Failed,
        };
        return new(entry, completion, BuildCommand(descriptor, job, completion, retry), status);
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
        var (entry, completion, _, status) = write;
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
                await WakeAsync(complete, job, ns, hostCt);

                // Handler cancel: cancel the descendant subtree as follow-up transactions (the completion
                // above already raised this job's own latch in-routine). A first try that committed and lost its
                // answer reads back Cancelled, and the walk is idempotent, so it runs then too; a crash before the
                // walk leaves the descendants to an operator cancel of this job, which walks them again.
                if (completion.HandlerStatusCode == JobStatusCode.Cancelled && !retired && (landed || complete.IsCancelled))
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
            ? Backoff.Exponential(first, first > RepeatBackoff.MaxDelay ? first : RepeatBackoff.MaxDelay)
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

    /// <summary>
    /// Publishes on the FINAL state the routine reports, never the category the caller guessed: a signal that arrived
    /// Set while the handler ran lands the job Ready inside complete_executions, which no other publish site sees. A
    /// final Ready wakes the namespace's claim loops (due now is WorkAvailable, a run time ahead of db_now is
    /// HorizonChanged so sleeping loops re-read their horizon); a final terminal status wakes the job's completion
    /// channel for a colocated CallAsync caller.
    /// </summary>
    private async Task WakeAsync(CompleteExecutionsRow complete, ClaimedJob job, string ns, CancellationToken ct)
    {
        var terminal = complete.FinalJobStatusCode is { } finalStatus && ((JobStatusCode)finalStatus).IsFinished;
        if (complete.FinalJobStatusCode == (byte)JobStatusCode.Ready)
        {
            var wakeReason =
                complete.FinalNextRunAtUtc is { } nextRun && nextRun > complete.DbNowUtc
                    ? WorkerWakeupReason.HorizonChanged
                    : WorkerWakeupReason.WorkAvailable;
            await wakeupPublisher.WakeAsync(WorkerWakeupChannel.WorkerNamespace(ns), wakeReason, ct);
        }
        else if (terminal)
        {
            await wakeupPublisher.WakeAsync(WorkerWakeupChannel.JobCompletion(job.JobId), WorkerWakeupReason.JobFinished, ct);
        }

        // The completion handed a lane to its next member inside complete_executions; lanes are namespace-scoped,
        // so the member is claimable in this namespace.
        if (complete.LanePromoted)
        {
            await wakeupPublisher.WakeAsync(WorkerWakeupChannel.WorkerNamespace(ns), WorkerWakeupReason.WorkAvailable, ct);
        }

        // It settled a firing (a slot back to Idle or stopped, a per-occurrence root finished) and so made the schedules
        // waiting on it due: this host's schedule admitter takes them now instead of at its safety poll.
        var scheduled = job.Kind == JobKindCode.Permanent || job.ScheduleId is not null;
        if (scheduled && (terminal || complete.FinalJobStatusCode == (byte)JobStatusCode.Idle))
        {
            await wakeupPublisher.WakeAsync(WorkerWakeupChannel.Admission(ns), WorkerWakeupReason.WorkAvailable, ct);
        }

        // A terminal child's raise flipped its Suspended parent to Ready inside complete_executions;
        // the routine knows only the parent's numeric namespace id, so every worker namespace hears it.
        if (complete.ParentReleased)
        {
            await wakeupPublisher.WakeAsync(WorkerWakeupChannel.AllWorkerNamespaces, WorkerWakeupReason.WorkAvailable, ct);
        }
    }

    /// <summary>One entry's write as planned: the completion after the deadline guard, its batch row, and its status.</summary>
    private readonly record struct PlannedWrite(
        InFlightJob Entry,
        ExecutionCompletion Completion,
        CompleteExecutionsValues Row,
        RunOnceStatus Status
    );
}
