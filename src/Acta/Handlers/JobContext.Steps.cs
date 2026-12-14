using System.Diagnostics;

namespace Acta;

public abstract partial class JobContext
{
    /// <summary>The at-most-once step whose body this async flow is running, if any.</summary>
    private readonly AsyncLocal<string?> _atMostOnceStep = new();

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

        await RunStepCoreAsync(name, body, atMostOnce, CancellationToken);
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

        return await RunStepCoreAsync(name, body, atMostOnce, CancellationToken);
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

        await RunStepCoreAsync(name, _ => body(), atMostOnce, CancellationToken);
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

        return await RunStepCoreAsync(name, _ => body(), atMostOnce, CancellationToken);
    }

    /// <summary>
    /// An at-most-once step marks the calling async flow, so a suspension anywhere in its body, nested steps included, is
    /// refused. The mark ends with the calling <c>RunStepAsync</c>.
    /// </summary>
    private void MarkAtMostOnce(string name, bool atMostOnce)
    {
        if (atMostOnce)
        {
            _atMostOnceStep.Value = name;
        }
    }

    /// <summary>
    /// Refuses a call that can suspend the job when it runs inside an at-most-once step body, before the call writes
    /// anything: the resume would replay the job from the top, where an at-most-once body never runs twice.
    /// </summary>
    private void ThrowIfInAtMostOnceStep(string call)
    {
        if (_atMostOnceStep.Value is { } step)
        {
            throw AtMostOnceSuspensionRefused(call, step);
        }
    }

    /// <summary>The refusal of a suspension inside the at-most-once step <paramref name="step"/>, at the call or in the body.</summary>
    private protected static InvalidOperationException AtMostOnceSuspensionRefused(string call, string step) =>
        new(
            $"{call} inside the AtMostOnce step '{step}' is refused: it can suspend the job, and resuming replays the "
                + "job from the top, which would run the step's body again. Move the wait out of the step."
        );

    /// <summary>
    /// Subclass sink: runs the void step orchestration (body and record, after an at-most-once step's start). Returns
    /// normally on success; a body failure propagates, or for an at-most-once step becomes
    /// <see cref="StepFailedException"/>. The body is handed a <see cref="StepContext"/> keyed by the job's reset count.
    /// </summary>
    private protected abstract Task RunStepCoreAsync(string name, Func<StepContext, Task> body, bool atMostOnce, CancellationToken ct);

    /// <summary>
    /// Subclass sink: result-returning step orchestration. Returns the (possibly replayed) result; throws as described on
    /// <see cref="RunStepCoreAsync(string, Func{StepContext, Task}, bool, CancellationToken)"/>.
    /// </summary>
    private protected abstract Task<TResult> RunStepCoreAsync<TResult>(
        string name,
        Func<StepContext, Task<TResult>> body,
        bool atMostOnce,
        CancellationToken ct
    );
}
