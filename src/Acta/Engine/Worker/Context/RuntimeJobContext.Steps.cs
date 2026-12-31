using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

namespace Acta;

internal sealed partial class RuntimeJobContext
{
    /// <summary>
    /// Total byte budget for the step results one attempt preloads. A step the preload's read leaves out is resolved on
    /// demand through <c>StartJobStepAsync</c>.
    /// </summary>
    internal const long MaxPreloadedStepBytes = 4L * 1024 * 1024;

    private readonly Lock _preloadGate = new();
    private Func<CancellationToken, Task<DbTransaction>>? _beginStep;
    private Dictionary<string, GetJobStepStateStep>? _replayedSteps;

    /// <summary>
    /// Names with a row that <see cref="_replayedSteps"/> holds no answer for, so <c>start_job_step</c> answers them: an
    /// unfinished or failed row, a result the preload left out for size, and a step this execution recorded. An ordinary
    /// step named in neither has no row, and its success is its one write unless its call asks for a stored start.
    /// </summary>
    private HashSet<string>? _storedSteps;

    /// <summary>
    /// Names whose call is between its start and its record in this execution. A second call for one of them is refused
    /// before its body runs: a step name names one step of the job, so two bodies under it would both take effect.
    /// </summary>
    private HashSet<string>? _runningSteps;

    /// <summary>The job's count of state resets, which a step is recorded under: 0 on a job that never reset.</summary>
    private long _resetCount;
    private ConditionalWeakTable<Exception, string>? _stepFailures;
    private Task? _preloadTask;
    private int _preloadGeneration;
    private bool _stepsPreloaded;

    /// <summary>The text a failure is stored with: the exception's own, or what another attempt's control is doing here.</summary>
    internal string FailureTextOf(Exception ex) =>
        ex is JobControlException control && !Threw(control) ? SwallowedControlException.OfAnotherAttempt(control) : ex.FailureText();

    /// <summary>The step <paramref name="ex"/> came out of, the innermost of nested ones, or null when it came out of none.</summary>
    internal string? FailedStepName(Exception ex) =>
        ex switch
        {
            StepFailedException failed => failed.StepName,
            StepInterruptedException interrupted => interrupted.StepName,
            StepOwnershipLostException lost => lost.StepName,
            StepResultContractMismatchException mismatch => mismatch.StepName,
            OutcomeUnknownException
                when UnknownCommit is { } lost && (ReferenceEquals(ex, lost) || ReferenceEquals(ex.InnerException, lost)) => lost.StepName,
            _ => _stepFailures?.TryGetValue(ex, out var failedName) == true ? failedName : null,
        };

    /// <summary>A reset left the job no step row, under <paramref name="resetCount"/>.</summary>
    private void InvalidatePreloadedSteps(long resetCount)
    {
        lock (_preloadGate)
        {
            _preloadGeneration++;
            _replayedSteps = null;
            _storedSteps = null;
            _resetCount = resetCount;
            _stepsPreloaded = true;
            _preloadTask = null;
        }
    }

    private async ValueTask<GetJobStepStateStep?> TryGetPreloadedStepAsync(string name, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ExecutionNumber <= 1)
        {
            return null;
        }

        Task inFlight;
        lock (_preloadGate)
        {
            if (_stepsPreloaded)
            {
                return _replayedSteps is { } cached && cached.TryGetValue(name, out var hit) ? hit : null;
            }

            if (_preloadTask is null)
            {
                var generation = _preloadGeneration;
                var started = PreloadStepsCoreAsync(generation);
                if (!started.IsCompleted)
                {
                    _preloadTask = started;
                }
                inFlight = started;
            }
            else
            {
                inFlight = _preloadTask;
            }
        }

        // PreloadStepsCoreAsync already passes this.CancellationToken: awaiting inFlight directly avoids racing
        // WaitAsync(ct) against FencedAsync's synchronous inFlightJob?.Cancel(), which would mask ExecutionFencedException.
        if (ct == CancellationToken)
        {
            await inFlight;
        }
        else
        {
            try
            {
                await inFlight.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                if (Fenced)
                {
                    await inFlight;
                }
                else
                {
                    _ = inFlight.ContinueWith(
                        static t => _ = t.Exception,
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default
                    );
                    throw;
                }
            }
        }

        if (Fenced)
        {
            throw new ExecutionFencedException($"Job {JobId} attempt {ExecutionNumber} was already fenced out; the write was not sent.");
        }

        ct.ThrowIfCancellationRequested();

        lock (_preloadGate)
        {
            return _replayedSteps is { } steps && steps.TryGetValue(name, out var found) ? found : null;
        }
    }

    private async Task PreloadStepsCoreAsync(int generation)
    {
        try
        {
            var state = await FencedAsync(() => executionStore.GetJobStepStateAsync(Fence, MaxPreloadedStepBytes, CancellationToken));
            var replayed = state.Steps.ToDictionary(s => s.StepName, StringComparer.Ordinal);
            var stored = state.Stored.ToHashSet(StringComparer.Ordinal);

            lock (_preloadGate)
            {
                if (_preloadGeneration == generation)
                {
                    _replayedSteps = replayed;
                    _storedSteps = stored;
                    _resetCount = state.ResetCount;
                    _stepsPreloaded = true;
                    _preloadTask = null;
                }
            }
        }
        catch
        {
            lock (_preloadGate)
            {
                if (_preloadGeneration == generation)
                {
                    _preloadTask = null;
                }
            }
            throw;
        }
    }

    private protected override Task RunStepCoreAsync(
        string name,
        Func<StepContext, Task> body,
        bool atMostOnce,
        bool recordStart,
        CancellationToken ct
    ) => RunStepImplAsync<bool>(name, body, resultBody: null, atMostOnce, recordStart, ct);

    private protected override Task<TResult> RunStepCoreAsync<TResult>(
        string name,
        Func<StepContext, Task<TResult>> body,
        bool atMostOnce,
        bool recordStart,
        CancellationToken ct
    ) => RunStepImplAsync(name, action: null, body, atMostOnce, recordStart, ct);

    /// <summary>
    /// Durable step orchestration: answer a recorded step, refuse a name already running or a result type the JSON
    /// serializer has no metadata for, else run the body and record the success. An ordinary step no row holds has no
    /// start, and the record is its one write; an at-most-once step, a step asked to store its start, and any step
    /// with a row ask <c>start_job_step</c> first (invoke, replay, failed, or interrupted). An ordinary body's failure
    /// propagates and fails the attempt, so the job's retry runs it again; an at-most-once body's failure is recorded
    /// terminal first, unless its outcome is unknown. A debugger stops on the failure once, where the attempt ends.
    /// </summary>
    [DebuggerDisableUserUnhandledExceptions]
    private async Task<TResult> RunStepImplAsync<TResult>(
        string name,
        Func<StepContext, Task>? action,
        Func<StepContext, Task<TResult>>? resultBody,
        bool atMostOnce,
        bool recordStart,
        CancellationToken ct
    )
    {
        if (Fenced)
        {
            throw new ExecutionFencedException($"Job {JobId} attempt {ExecutionNumber} was already fenced out; the write was not sent.");
        }

        ct.ThrowIfCancellationRequested();

        if (await TryGetPreloadedStepAsync(name, ct) is { } preloaded)
        {
            ct.ThrowIfCancellationRequested();
            RecordStep("reused");
            return resultBody is not null ? DeserializeStepResult<TResult>(name, preloaded.ResultFormatId, preloaded.Result) : default!;
        }

        bool stored;
        long resetCount;
        lock (_preloadGate)
        {
            if (!(_runningSteps ??= new HashSet<string>(StringComparer.Ordinal)).Add(name))
            {
                // Not retried: a retry would replay the first call's result into every call of the name.
                RecordStep("failed");
                throw new StepFailedException(
                    name,
                    "it is already running in this attempt. A step name names one step of its job, so each parallel "
                        + $"item needs a name of its own, such as '{name}-42'"
                );
            }

            stored = _storedSteps?.Contains(name) == true;
            resetCount = _resetCount;
        }

        try
        {
            StartJobStepResponse? start = null;
            if (atMostOnce || recordStart || stored)
            {
                start = await FencedAsync(() => executionStore.StartJobStepAsync(Fence, name, atMostOnce, ct));
                RememberStored(name, resetCount);
                switch (start.Outcome)
                {
                    case StartJobStepOutcomeCode.ReplaySuccess:
                        RecordStep("reused");
                        return resultBody is not null ? DeserializeStepResult<TResult>(name, start.ResultFormatId, start.Result) : default!;
                    case StartJobStepOutcomeCode.Failed:
                        throw new StepFailedException(name, start.FailureMessage);
                    case StartJobStepOutcomeCode.Interrupted:
                        // An AtMostOnce step re-entered before its outcome was recorded: the row was terminalized
                        // Interrupted by start_job_step. Do NOT run the body; the outcome is ambiguous (ran 0 or 1
                        // times) and the handler must reconcile externally.
                        RecordStep("interrupted");
                        throw new StepInterruptedException(name);
                    case StartJobStepOutcomeCode.Invoke:
                    case StartJobStepOutcomeCode.InvokeAgain:
                        break;
                    default:
                        throw new InvalidOperationException(
                            $"start_job_step returned an unknown outcome for job {JobRef.Bare}, step '{name}'."
                        );
                }
            }

            // Asked before the step's span starts, which stands for a body that ran.
            if (resultBody is not null && JsonRefusal<TResult>() is { } refusal)
            {
                var reason = $"its body was not run: {refusal}";
                if (atMostOnce)
                {
                    // Recorded as a body's failure is, so the step ends Failed rather than started, and a restart
                    // runs it.
                    throw await RecordFailureAsync(name, start!.Version, resetCount, new NotSupportedException(reason));
                }

                RecordStep("failed");
                throw new StepFailedException(name, reason);
            }

            using var span = JobTrace.StartStep(JobRef, JobNamespace, JobName, name);
            var step = new StepContext(
                JobId,
                _beginStep ??= executionStore.BeginStepTransactionAsync,
                AttemptServices,
                jobOperations,
                _log,
                name,
                JobRef,
                ct
            );
            TResult result;
            try
            {
                result = await InvokeStepAsync(step, action, resultBody, atMostOnce, start, resetCount, ct);
            }
            catch (Exception ex)
                when (span is not null
                    && !Threw(ex)
                    && ex is not ExecutionFencedException
                    && (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                )
            {
                // The step's own failure, by the rule InvokeStepAsync fails a body by.
                JobTrace.Fail(span, ex);
                throw;
            }
            finally
            {
                if (step.Opened is not null)
                {
                    await step.EndAsync();
                }
            }

            await step.WakeAsync();
            return result;
        }
        finally
        {
            lock (_preloadGate)
            {
                _runningSteps.Remove(name);
            }
        }
    }

    /// <summary>
    /// Runs the body of a step and records its success: under <paramref name="start"/>'s version when
    /// <c>start_job_step</c> answered for it, and as the step's one write, under <paramref name="resetCount"/>, when it
    /// is null. An at-most-once step always has a start. If the body opens a transaction, record on it and commit both.
    /// </summary>
    [DebuggerDisableUserUnhandledExceptions]
    private async Task<TResult> InvokeStepAsync<TResult>(
        StepContext step,
        Func<StepContext, Task>? action,
        Func<StepContext, Task<TResult>>? resultBody,
        bool atMostOnce,
        StartJobStepResponse? start,
        long resetCount,
        CancellationToken ct
    )
    {
        var name = step.Name;
        TResult value;
        try
        {
            value = await RunBodyAsync();
        }
        catch (JobControlException ended) when (atMostOnce && Threw(ended) && ended is HandlerFailException or HandlerCancelException)
        {
            // The body ended the job and said why, so its step failed as one whose body threw does, and a restart runs it
            // again. A body that reset the job's state took the step's row with it; the job still ends as asked, since a
            // retry would run the body again.
            try
            {
                _ = await FailAsync(ended);
            }
            catch (StepOwnershipLostException) { }
            throw;
        }
        catch (JobControlException control) when (atMostOnce && Threw(control))
        {
            // A wait begun outside the body and awaited inside it got past the refusal at the call; resuming it would
            // find the step started and interrupt it, so it is refused here.
            throw await FailAsync(AtMostOnceSuspensionRefused($"A {control.GetType().Name}", name));
        }
        catch (Exception ex)
            when (!Threw(ex) && ex is not ExecutionFencedException && (ex is not OperationCanceledException || !ct.IsCancellationRequested))
        {
            // A business failure. A cancel of the attempt is NOT caught here, nor a control verb an ordinary body
            // called (fail, cancel, reschedule, a wait), nor a write the fence refused: each decides the attempt's
            // outcome, not this step's.
            if (!atMostOnce)
            {
                RecordStep("failed");
                LazyInitializer.EnsureInitialized(ref _stepFailures).TryAdd(ex, name);
                throw;
            }

            // A body that cannot tell whether its effect happened, itself or through a step inside it, ends the step as a
            // crash does: left started, so no retry or restart runs the body again.
            if (UnknownOutcomeIn(ex) is { } unknown)
            {
                RecordStep("interrupted");
                throw new StepInterruptedException(name, unknown, ex);
            }

            throw await FailAsync(ex);
        }

        // A body that returned after a step's commit threw in this attempt is not recorded: the attempt is
        // over, and a record written now would hide a step inside the body whose commit did not land.
        if (UnknownCommit is { } lost)
        {
            RecordStep(atMostOnce ? "interrupted" : "failed");
            throw atMostOnce ? new StepInterruptedException(name, lost, lost) : (Exception)new OutcomeUnknownException(lost.Message, lost);
        }

        step.CheckForCommit();
        JobPayload payload;
        try
        {
            payload = resultBody is null || value is null ? JobPayload.None : JsonSerializer().Serialize(value);
        }
        catch (Exception ex)
            when (!Threw(ex) && ex is not StepFailedException && (ex is not OperationCanceledException || !ct.IsCancellationRequested))
        {
            RecordStep("failed");
            throw Unrecorded($"it could not be serialized: {ex.Message.TrimEnd('.')}", ex);
        }

        if (payload.IsJsonNull)
        {
            payload = JobPayload.None;
        }

        var size = payload.Data.Length;
        var ceiling = JobsOptions.ResultCeilingBytes(maxInlinePayloadBytes);
        if (size > ceiling)
        {
            RecordStep("failed");
            throw Unrecorded($"it is {size} bytes, over the {ceiling}-byte ceiling on a stored result", cause: null);
        }

        if (size > maxInlinePayloadBytes && _log.IsEnabled(LogLevel.Warning))
        {
            ActaLog.ResultOverCap(_log, JobName, JobRef.ToString(), $"step '{name}': {size} bytes, cap {maxInlinePayloadBytes} bytes");
        }

        var command = new RecordJobStepCommand(
            Fence,
            name,
            Succeeded: true,
            payload.Format.Id,
            payload.IsNone ? null : payload.Data.ToArray(),
            FailureMessage: null,
            start?.Version,
            resetCount
        );
        // The body has returned, so its effect is a fact: an attempt-level cancel must not lose the record, while
        // a hard host stop still bounds shutdown. The fence still refuses an attempt that no longer holds the job.
        RecordJobStepResponse success;
        if (step.Opened is { } transaction)
        {
            success = await RecordAndCommitAsync(name, command, step, transaction);
        }
        else
        {
            // Remembered before the record is sent: when its answer is lost, a handler that calls the step again is
            // answered what was stored, and the body does not run a second time.
            if (start is null)
            {
                RememberStored(name, resetCount);
            }

            success = await RecordJobStepAsync(command, HardStopToken);
        }

        if (success.Outcome == RecordJobStepOutcomeCode.StaleVersion)
        {
            throw new StepOwnershipLostException(name);
        }

        // A step recorded on its own transaction is remembered once the commit has answered: a record that fails there
        // rolls back with the body's writes, and a commit that throws refuses every later call.
        if (start is null && step.Opened is not null)
        {
            RememberStored(name, resetCount);
        }

        RecordStep("succeeded");
        return value;

        async Task<StepFailedException> FailAsync(Exception cause)
        {
            // Release the writer before recording a terminal failure on another connection (SQLite has one writer).
            await step.EndAsync();
            return await RecordFailureAsync(name, start!.Version, resetCount, cause);
        }

        async Task<TResult> RunBodyAsync()
        {
            step.Enter(atMostOnce);
            try
            {
                if (resultBody is not null)
                {
                    return await resultBody(step);
                }
                await action!(step);
                return default!;
            }
            finally
            {
                await step.SealAsync();
            }
        }

        StepFailedException Unrecorded(string why, Exception? cause) =>
            new(name, $"its body ran, and its result was not recorded: {why}", cause);
    }

    /// <summary>
    /// The step has a row, from its start or its record, or a record now on its way may store one: a later call for
    /// its name in this execution asks <c>start_job_step</c>, even without a requested start. A reset clears the names.
    /// </summary>
    private void RememberStored(string name, long resetCount)
    {
        lock (_preloadGate)
        {
            if (_resetCount == resetCount)
            {
                (_storedSteps ??= new HashSet<string>(StringComparer.Ordinal)).Add(name);
            }
        }
    }

    private Task<RecordJobStepResponse> RecordJobStepAsync(RecordJobStepCommand command, CancellationToken ct) =>
        FencedAsync(() => executionStore.RecordJobStepAsync(command, ct));

    /// <summary>
    /// The unknown outcome <paramref name="ex"/> is or carries, or null: an inner exception at any depth, or any one an
    /// aggregate holds, since a known failure beside it does not settle it. Unlike
    /// <see cref="NonRetryableExceptions.WrappedControl"/>, it looks inside Acta's own exceptions too.
    /// </summary>
    private static Exception? UnknownOutcomeIn(Exception? ex) =>
        ex switch
        {
            null or OutcomeUnknownException or StepInterruptedException => ex,
            AggregateException aggregate => aggregate.InnerExceptions.Select(UnknownOutcomeIn).FirstOrDefault(found => found is not null),
            _ => UnknownOutcomeIn(ex.InnerException),
        };

    /// <summary>Records an at-most-once step's failure terminal and answers the exception its call throws.</summary>
    private async Task<StepFailedException> RecordFailureAsync(string name, long version, long resetCount, Exception cause)
    {
        var message = FailureTextOf(cause).Truncate(ActaTextLimits.StepFailureMessage);
        var failure = await RecordJobStepAsync(
            new RecordJobStepCommand(Fence, name, Succeeded: false, ResultFormatId: 0, Result: null, message, version, resetCount),
            // The step has failed, and a cancel of the attempt must not lose that, as it must not lose a success.
            HardStopToken
        );

        if (failure.Outcome == RecordJobStepOutcomeCode.StaleVersion)
        {
            throw new StepOwnershipLostException(name);
        }

        RecordStep("failed");
        if (_log.IsEnabled(LogLevel.Warning))
        {
            ActaLog.StepFailed(_log, JobName, JobRef.ToString(), $"step '{name}': {message}");
        }
        return new StepFailedException(name, message, cause);
    }

    /// <summary>
    /// A replayed step's stored result; a serializer that cannot read it throws to the attempt as a contract mismatch. A step
    /// that returned null stored none and replays as null, which a non-nullable value type cannot hold.
    /// </summary>
    [DebuggerDisableUserUnhandledExceptions]
    private TResult DeserializeStepResult<TResult>(string name, byte resultFormatId, byte[]? result)
    {
        try
        {
            if (result is null)
            {
                return default(TResult) is null ? default! : throw new InvalidOperationException($"Step '{name}' stored no result.");
            }

            var serializer = serializers.Resolve(resultFormatId);
            var payload = JobPayload.Trusted(serializer.Format, result);
            return serializer.Deserialize<TResult>(payload)!;
        }
        catch (Exception ex) when (ex is not StepResultContractMismatchException)
        {
            throw new StepResultContractMismatchException(name, typeof(TResult), ex);
        }
    }

    private void RecordStep(string outcome)
    {
        // step_name is deliberately NOT a metric tag (user-defined means unbounded cardinality); it lives
        // on the log line only. The counter is tagged (namespace, job_name, outcome).
        metrics?.RecordStep(JobNamespace, JobName, outcome);
    }

    /// <summary>
    /// Writes the record on the body's transaction and commits both. A lost fence leaves the transaction to
    /// roll back. A commit that throws leaves the outcome unknown.
    /// </summary>
    private async Task<RecordJobStepResponse> RecordAndCommitAsync(
        string name,
        RecordJobStepCommand command,
        StepContext step,
        DbTransaction transaction
    )
    {
        if (!IsOpen(transaction, step.OpenedConnection!))
        {
            RecordStep("failed");
            throw new StepFailedException(
                name,
                "its body committed, rolled back or disposed the step's transaction, which Acta commits with the step's record"
            );
        }

        var recorded = await FencedAsync(() => executionStore.RecordJobStepAsync(command, transaction, HardStopToken));
        if (recorded.Outcome == RecordJobStepOutcomeCode.StaleVersion)
        {
            return recorded;
        }

        try
        {
            await executionStore.CommitStepTransactionAsync(transaction);
        }
        catch (Exception ex)
        {
            RecordStep("failed");
            throw CommitUnknown(name, ex);
        }

        return recorded;
    }

    /// <summary>
    /// Whether <paramref name="transaction"/> still takes commands on the step's <paramref name="connection"/>: each
    /// provider's transaction refuses to answer its isolation level once it was committed, rolled back or disposed, and
    /// one that names another connection has passed to the pool's next user (<see cref="StepContext.PassedOn"/>).
    /// </summary>
    private static bool IsOpen(DbTransaction transaction, DbConnection connection)
    {
        try
        {
            _ = transaction.IsolationLevel;
            return ReferenceEquals(transaction.Connection, connection) && connection.State == ConnectionState.Open;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
