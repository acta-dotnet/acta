using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Acta;

internal sealed partial class RuntimeJobContext
{
    /// <summary>
    /// Total cached byte budget for preloaded step results on one attempt. Steps whose payload would push the cache
    /// past this ceiling are skipped by the preload and resolved on demand through <c>StartJobStepAsync</c>.
    /// </summary>
    internal const long MaxPreloadedStepBytes = 4L * 1024 * 1024;

    private readonly Lock _preloadGate = new();
    private Dictionary<string, ListSucceededJobStepsItem>? _replayedSteps;
    private Task? _preloadTask;
    private int _preloadGeneration;
    private bool _stepsPreloaded;

    private void InvalidatePreloadedSteps()
    {
        lock (_preloadGate)
        {
            _preloadGeneration++;
            _replayedSteps = null;
            _stepsPreloaded = true;
            _preloadTask = null;
        }
    }

    private async ValueTask<ListSucceededJobStepsItem?> TryGetPreloadedStepAsync(string name, CancellationToken ct)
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
            var listed = await FencedAsync(() => executionStore.ListSucceededJobStepsAsync(Fence, CancellationToken));
            Dictionary<string, ListSucceededJobStepsItem>? map = null;
            if (listed.Steps.Count > 0)
            {
                long cachedBytes = 0;
                for (var i = 0; i < listed.Steps.Count; i++)
                {
                    var item = listed.Steps[i];
                    var itemBytes = item.Result?.Length ?? 0;
                    if (cachedBytes + itemBytes > MaxPreloadedStepBytes)
                    {
                        continue;
                    }

                    map ??= new Dictionary<string, ListSucceededJobStepsItem>(listed.Steps.Count - i, StringComparer.Ordinal);
                    map[item.StepName] = item;
                    cachedBytes += itemBytes;
                }
            }

            lock (_preloadGate)
            {
                if (_preloadGeneration == generation)
                {
                    _replayedSteps = map;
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
        Func<StepContext, Task<bool>>? check,
        CancellationToken ct
    ) =>
        RunStepImplAsync<bool>(
            name,
            [DebuggerDisableUserUnhandledExceptions]
            async (step) =>
            {
                await body(step);
                return false;
            },
            storeResult: false,
            atMostOnce,
            check is null ? null : async step => (await check(step), false),
            ct
        );

    private protected override Task<TResult> RunStepCoreAsync<TResult>(
        string name,
        Func<StepContext, Task<TResult>> body,
        bool atMostOnce,
        Func<StepContext, Task<(bool Found, TResult Value)>>? check,
        CancellationToken ct
    ) => RunStepImplAsync(name, body, storeResult: true, atMostOnce, check, ct);

    /// <summary>
    /// Durable step orchestration: start (invoke, replay, failed, or interrupted), ask the check of a step started before,
    /// run the body unless the check found its effect, record the success. An ordinary body's failure, or a check's,
    /// propagates and fails the attempt, so the job's retry runs it again; an at-most-once body's failure is recorded
    /// terminal first, unless its outcome is unknown. A debugger stops on the failure once, where the attempt ends.
    /// </summary>
    [DebuggerDisableUserUnhandledExceptions]
    private async Task<TResult> RunStepImplAsync<TResult>(
        string name,
        Func<StepContext, Task<TResult>> body,
        bool storeResult,
        bool atMostOnce,
        Func<StepContext, Task<(bool Found, TResult Value)>>? check,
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
            return storeResult ? DeserializeStepResult<TResult>(name, preloaded.ResultFormatId, preloaded.Result) : default!;
        }

        var start = await FencedAsync(() => executionStore.StartJobStepAsync(Fence, name, atMostOnce, ct));
        switch (start.Outcome)
        {
            case StartJobStepOutcomeCode.ReplaySuccess:
                RecordStep("reused");
                return storeResult ? DeserializeStepResult<TResult>(name, start.ResultFormatId, start.Result) : default!;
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
                throw new InvalidOperationException($"start_job_step returned an unknown outcome for job {JobRef.Bare}, step '{name}'.");
        }

        // The stored started number, so a step an earlier execution began keeps the key it was begun under.
        var step = new StepContext(name, JobRef, start.StartedExecutionNumber);
        TResult value;
        (bool Found, TResult Value) found = default;
        try
        {
            // Only a step started before can have had its effect without a record, so only then is the outside world asked.
            if (check is not null && start.Outcome == StartJobStepOutcomeCode.InvokeAgain)
            {
                found = await check(step);
            }

            value = found.Found ? found.Value : await body(step);
        }
        catch (JobControlException control) when (atMostOnce && control is not (HandlerFailException or HandlerCancelException))
        {
            // A wait begun outside the body and awaited inside it got past the refusal at the call; resuming it would
            // find the step started and interrupt it, so it is refused here. Fail and cancel end the job and pass
            // through.
            throw await RecordFailureAsync(name, start.Version, AtMostOnceSuspensionRefused($"A {control.GetType().Name}", name), ct);
        }
        catch (JobControlException control) when (check is not null && control is not (HandlerFailException or HandlerCancelException))
        {
            // The same carried wait in a check step: its resume would ask the check, which can find the body's effect and
            // skip the rest of the body. The refusal fails the job at once, the step left as it is.
            RecordStep("failed");
            throw CheckStepSuspensionRefused($"A {control.GetType().Name}", name);
        }
        catch (Exception ex)
            when (ex is not (JobControlException or ExecutionFencedException)
                && (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            )
        {
            // A business failure. A cancel of the attempt is NOT caught here, nor a control verb the body
            // called (fail, cancel, reschedule, a wait), nor a write the fence refused: each decides the attempt's
            // outcome, not this step's.
            if (!atMostOnce)
            {
                RecordStep("failed");
                throw;
            }

            // A body that cannot tell whether its effect happened, itself or through a step inside it, ends the step as a
            // crash does: left started, so no retry or restart runs the body again.
            if (ex is OutcomeUnknownException or StepInterruptedException)
            {
                RecordStep("interrupted");
                throw new StepInterruptedException(name, ex);
            }

            throw await RecordFailureAsync(name, start.Version, ex, ct);
        }

        // The body has run, or the check found its effect, and a null result, or one whose JSON is null, stores none. A result
        // that cannot be recorded fails the step for good rather than the attempt, whose retry would run the body again. The
        // step is left started, so an at-most-once body is not run by a restart either.
        JobPayload payload;
        try
        {
            payload = !storeResult || value is null ? JobPayload.None : JsonSerializer().Serialize(value);
        }
        catch (Exception ex)
            when (ex is not (JobControlException or StepFailedException)
                && (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            )
        {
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
            throw Unrecorded($"it is {size} bytes, over the {ceiling}-byte ceiling on a stored result", cause: null);
        }

        if (size > maxInlinePayloadBytes && _log.IsEnabled(LogLevel.Warning))
        {
            ActaLog.ResultOverCap(_log, JobName, JobRef.ToString(), $"step '{name}': {size} bytes, cap {maxInlinePayloadBytes} bytes");
        }

        var success = await CompleteJobStepAsync(
            new CompleteJobStepCommand(
                Fence,
                name,
                Succeeded: true,
                payload.Format.Id,
                payload.IsNone ? null : payload.Data.ToArray(),
                FailureMessage: null,
                start.Version
            ),
            // The body has returned, so its effect is a fact: an attempt-level cancel must not lose the record, while
            // a hard host stop still bounds shutdown. The fence still refuses an attempt that no longer holds the job.
            HardStopToken
        );

        if (success.Outcome == CompleteJobStepOutcomeCode.StaleVersion)
        {
            throw new StepOwnershipLostException(name);
        }

        RecordStep(found.Found ? "found" : "succeeded");
        return value;

        StepFailedException Unrecorded(string why, Exception? cause)
        {
            RecordStep("failed");
            return new StepFailedException(
                name,
                found.Found
                    ? $"its check found its effect, and the value found was not recorded: {why}"
                    : $"its body ran, and its result was not recorded: {why}",
                cause
            );
        }
    }

    private Task<CompleteJobStepResponse> CompleteJobStepAsync(CompleteJobStepCommand command, CancellationToken ct) =>
        FencedAsync(() => executionStore.CompleteJobStepAsync(command, ct));

    /// <summary>Records an at-most-once body's failure terminal and answers the exception its call throws.</summary>
    private async Task<StepFailedException> RecordFailureAsync(string name, long version, Exception cause, CancellationToken ct)
    {
        var message = cause.FailureText().Truncate(ActaTextLimits.StepFailureMessage);
        var failure = await CompleteJobStepAsync(
            new CompleteJobStepCommand(Fence, name, Succeeded: false, ResultFormatId: 0, Result: null, message, version),
            ct
        );

        if (failure.Outcome == CompleteJobStepOutcomeCode.StaleVersion)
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
}
