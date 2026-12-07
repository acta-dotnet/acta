using System.Diagnostics;

namespace Acta;

public abstract partial class JobContext
{
    /// <summary>The at-most-once or check step whose body this async flow is running, if any.</summary>
    private readonly AsyncLocal<(string Name, bool AtMostOnce)?> _markedStep = new();

    /// <summary>
    /// Runs <paramref name="body"/> as a durable step named <paramref name="name"/> (kebab-case, unique per Job): the first
    /// pass records the outcome, and a replay of a succeeded step returns without re-running it. A body that throws fails the
    /// attempt, which the parent <c>[Job]</c>'s <c>MaxAttempts</c> and <c>Backoff</c> retry. A crash between the effect and its
    /// record re-runs the body, as does the resume after a wait inside it: send <see cref="StepContext.IdempotencyKey"/> with
    /// the effect. <paramref name="atMostOnce"/>, read on every pass, runs it zero or one times: a throw is final, a replay that
    /// finds it started but unrecorded throws <see cref="StepInterruptedException"/>, and a call in it that can suspend the job throws.
    /// </summary>
    [DebuggerDisableUserUnhandledExceptions]
    public async Task RunStepAsync(string name, Func<StepContext, Task> body, bool atMostOnce = false)
    {
        name = NameSyntax.CanonicalizeDurable(name, nameof(name));
        ArgumentNullException.ThrowIfNull(body);
        MarkAtMostOnce(name, atMostOnce);

        await RunStepCoreAsync(name, body, atMostOnce, check: null, CancellationToken);
    }

    /// <summary>
    /// Result-returning variant of
    /// <see cref="RunStepAsync(string, Func{StepContext, Task}, bool)"/>:
    /// a replay of a succeeded step returns the stored result as <typeparamref name="TResult"/> without re-running the body,
    /// or throws <see cref="StepResultContractMismatchException"/> when it no longer fits. A null result stores none and
    /// replays as null; one that cannot be serialized or stored throws <see cref="StepFailedException"/>. Wrap each
    /// outside-world effect in its own step: an unwrapped call repeats on retry, and a crash between two in one re-runs both.
    /// </summary>
    [DebuggerDisableUserUnhandledExceptions]
    public async Task<TResult> RunStepAsync<TResult>(string name, Func<StepContext, Task<TResult>> body, bool atMostOnce = false)
    {
        name = NameSyntax.CanonicalizeDurable(name, nameof(name));
        ArgumentNullException.ThrowIfNull(body);
        MarkAtMostOnce(name, atMostOnce);

        return await RunStepCoreAsync(name, body, atMostOnce, check: null, CancellationToken);
    }

    /// <summary>
    /// Convenience overload of <see cref="RunStepAsync(string, Func{StepContext, Task}, bool)"/> when the step body does not
    /// need <see cref="StepContext"/>.
    /// </summary>
    [DebuggerDisableUserUnhandledExceptions]
    public async Task RunStepAsync(string name, Func<Task> body, bool atMostOnce = false)
    {
        name = NameSyntax.CanonicalizeDurable(name, nameof(name));
        ArgumentNullException.ThrowIfNull(body);
        MarkAtMostOnce(name, atMostOnce);

        await RunStepCoreAsync(name, _ => body(), atMostOnce, check: null, CancellationToken);
    }

    /// <summary>
    /// Convenience overload of <see cref="RunStepAsync{TResult}(string, Func{StepContext, Task{TResult}}, bool)"/> when the
    /// step body does not need <see cref="StepContext"/>.
    /// </summary>
    [DebuggerDisableUserUnhandledExceptions]
    public async Task<TResult> RunStepAsync<TResult>(string name, Func<Task<TResult>> body, bool atMostOnce = false)
    {
        name = NameSyntax.CanonicalizeDurable(name, nameof(name));
        ArgumentNullException.ThrowIfNull(body);
        MarkAtMostOnce(name, atMostOnce);

        return await RunStepCoreAsync(name, _ => body(), atMostOnce, check: null, CancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="body"/> as a durable step whose <paramref name="check"/> asks the outside world whether the body's
    /// effect already happened. The check is asked only when the step was started and has no recorded result, in the same
    /// attempt or a later one: never on a first start, and never after <c>ResetStateAsync</c>. A value it answers is recorded
    /// as the step's result and the body does not run; null runs the body. The check is handed the body's
    /// <see cref="StepContext"/>, must change nothing, and answers only for this step's own effect. A wait, sleep,
    /// reschedule, pause or child wait in the body fails the job at once.
    /// </summary>
    public Task<TResult> RunStepWithCheckAsync<TResult>(
        string name,
        Func<StepContext, Task<TResult>> body,
        Func<StepContext, Task<TResult?>> check
    )
        where TResult : class?
    {
        ArgumentNullException.ThrowIfNull(check);
        return RunCheckStepAsync(name, body, async step => await check(step) is { } found ? (true, found) : (false, default!));
    }

    /// <inheritdoc cref="RunStepWithCheckAsync{TResult}(string, Func{StepContext, Task{TResult}}, Func{StepContext, Task{TResult}})"/>
    public Task<TResult> RunStepWithCheckAsync<TResult>(
        string name,
        Func<StepContext, Task<TResult>> body,
        Func<StepContext, Task<TResult?>> check
    )
        where TResult : struct
    {
        ArgumentNullException.ThrowIfNull(check);
        return RunCheckStepAsync(name, body, async step => await check(step) is { } found ? (true, found) : (false, default));
    }

    /// <summary>
    /// Runs <paramref name="body"/>, which has no result, as a durable step whose <paramref name="check"/> asks the outside
    /// world whether its effect already happened. The check is asked only when the step was started and has no recorded
    /// result, in the same attempt or a later one: never on a first start, and never after <c>ResetStateAsync</c>. True records
    /// the step as succeeded and the body does not run; false runs the body. The check is handed the body's
    /// <see cref="StepContext"/>, must change nothing, and answers only for this step's own effect. A wait, sleep,
    /// reschedule, pause or child wait in the body fails the job at once.
    /// </summary>
    [DebuggerDisableUserUnhandledExceptions]
    public async Task RunStepWithCheckAsync(string name, Func<StepContext, Task> body, Func<StepContext, Task<bool>> check)
    {
        name = NameSyntax.CanonicalizeDurable(name, nameof(name));
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(check);
        _markedStep.Value = (name, AtMostOnce: false);

        await RunStepCoreAsync(name, body, atMostOnce: false, check, CancellationToken);
    }

    /// <summary>A check step with a result. It marks the calling async flow, as an at-most-once step does.</summary>
    [DebuggerDisableUserUnhandledExceptions]
    private async Task<TResult> RunCheckStepAsync<TResult>(
        string name,
        Func<StepContext, Task<TResult>> body,
        Func<StepContext, Task<(bool Found, TResult Value)>> check
    )
    {
        name = NameSyntax.CanonicalizeDurable(name, nameof(name));
        ArgumentNullException.ThrowIfNull(body);
        _markedStep.Value = (name, AtMostOnce: false);

        return await RunStepCoreAsync(name, body, atMostOnce: false, check, CancellationToken);
    }

    /// <summary>
    /// An at-most-once step marks the calling async flow, so a suspension anywhere in its body, nested steps included, is
    /// refused. The mark ends with the calling <c>RunStepAsync</c>.
    /// </summary>
    private void MarkAtMostOnce(string name, bool atMostOnce)
    {
        if (atMostOnce)
        {
            _markedStep.Value = (name, AtMostOnce: true);
        }
    }

    /// <summary>
    /// Refuses a call that can suspend the job when it runs inside an at-most-once or check step body, before the call
    /// writes anything: the resume would replay the job from the top, where an at-most-once body never runs twice and a
    /// check step's check can find the body's effect and skip the rest of the body.
    /// </summary>
    private void ThrowIfInAtMostOnceStep(string call)
    {
        if (_markedStep.Value is { } step)
        {
            throw step.AtMostOnce ? AtMostOnceSuspensionRefused(call, step.Name) : (Exception)CheckStepSuspensionRefused(call, step.Name);
        }
    }

    /// <summary>The refusal of a suspension inside the at-most-once step <paramref name="step"/>, at the call or in the body.</summary>
    private protected static InvalidOperationException AtMostOnceSuspensionRefused(string call, string step) =>
        new(
            $"{call} inside the AtMostOnce step '{step}' is refused: it can suspend the job, and resuming replays the "
                + "job from the top, which would run the step's body again. Move the wait out of the step."
        );

    /// <summary>
    /// The refusal of a suspension inside the check step <paramref name="step"/>, at the call or in the body. It fails the job
    /// at once and leaves the step as it is, since a retry would ask the check, find the body's effect, and skip the rest.
    /// </summary>
    private protected static StepFailedException CheckStepSuspensionRefused(string call, string step) =>
        new(
            step,
            $"{call} inside a check step's body is refused: a resume would ask the check, which can find the body's effect and "
                + "skip the rest of the body. Move the wait between steps"
        );

    /// <summary>
    /// Subclass sink: runs the void step orchestration (start, check, body, record). Returns normally on success; a body
    /// failure propagates, or for an at-most-once step becomes <see cref="StepFailedException"/>. A
    /// <paramref name="check"/> is asked only when the step was started before and has no recorded result. The body and the
    /// check are handed one <see cref="StepContext"/>, numbered by the execution that started the step's row.
    /// </summary>
    private protected abstract Task RunStepCoreAsync(
        string name,
        Func<StepContext, Task> body,
        bool atMostOnce,
        Func<StepContext, Task<bool>>? check,
        CancellationToken ct
    );

    /// <summary>
    /// Subclass sink: result-returning step orchestration. Returns the (possibly replayed or found) result;
    /// throws as described on
    /// <see cref="RunStepCoreAsync(string, Func{StepContext, Task}, bool, Func{StepContext, Task{bool}}, CancellationToken)"/>.
    /// </summary>
    private protected abstract Task<TResult> RunStepCoreAsync<TResult>(
        string name,
        Func<StepContext, Task<TResult>> body,
        bool atMostOnce,
        Func<StepContext, Task<(bool Found, TResult Value)>>? check,
        CancellationToken ct
    );
}
