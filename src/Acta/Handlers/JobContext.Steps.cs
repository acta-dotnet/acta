using System.Diagnostics;

namespace Acta;

public abstract partial class JobContext
{
    /// <summary>The at-most-once step whose body this async flow is running, if any.</summary>
    private readonly AsyncLocal<string?> _atMostOnceStep = new();

    private OutcomeUnknownException? _unknownCommit;

    /// <summary>
    /// The first commit of a database step that threw in this attempt. Every later call on this context throws
    /// it again, and the worker fails the attempt of a handler that returned after it.
    /// </summary>
    internal OutcomeUnknownException? UnknownCommit => Volatile.Read(ref _unknownCommit);

    /// <summary>
    /// Runs <paramref name="body"/> as the durable step <paramref name="name"/> (kebab-case, one step per Job: a call while its
    /// body runs throws <see cref="StepFailedException"/>): its success is recorded, and a replay returns it without running
    /// the body. A body that throws fails the attempt, and a retry runs it again, as a crash before the record and a wait inside
    /// it do: send <see cref="StepContext.IdempotencyKey"/> with the effect. <paramref name="atMostOnce"/>, read on every pass,
    /// runs it zero or one times: a throw is final, an unrecorded start throws <see cref="StepInterruptedException"/>, a suspending
    /// call throws. <paramref name="recordStart"/> stores the start too, one more write: the step lists pending while its body runs.
    /// </summary>
    [DebuggerDisableUserUnhandledExceptions]
    public async Task RunStepAsync(string name, Func<StepContext, Task> body, bool atMostOnce = false, bool recordStart = false)
    {
        ThrowIfRefused(nameof(RunStepAsync));
        name = NameSyntax.CanonicalizeDurable(name, nameof(name));
        ArgumentNullException.ThrowIfNull(body);
        MarkAtMostOnce(name, atMostOnce);

        await RunStepCoreAsync(name, body, atMostOnce, recordStart, CancellationToken);
    }

    /// <summary>
    /// Result-returning variant of
    /// <see cref="RunStepAsync(string, Func{StepContext, Task}, bool, bool)"/>:
    /// a replay of a succeeded step returns the stored result as <typeparamref name="TResult"/> without re-running the body,
    /// or throws <see cref="StepResultContractMismatchException"/> when it no longer fits. A null result stores none and
    /// replays as null; one that cannot be serialized or stored throws <see cref="StepFailedException"/>. Wrap each
    /// outside-world effect in its own step: an unwrapped call repeats on retry, and a crash between two in one re-runs both.
    /// </summary>
    [DebuggerDisableUserUnhandledExceptions]
    public async Task<TResult> RunStepAsync<TResult>(
        string name,
        Func<StepContext, Task<TResult>> body,
        bool atMostOnce = false,
        bool recordStart = false
    )
    {
        ThrowIfRefused(nameof(RunStepAsync));
        name = NameSyntax.CanonicalizeDurable(name, nameof(name));
        ArgumentNullException.ThrowIfNull(body);
        MarkAtMostOnce(name, atMostOnce);

        return await RunStepCoreAsync(name, body, atMostOnce, recordStart, CancellationToken);
    }

    /// <summary>
    /// Convenience overload of <see cref="RunStepAsync(string, Func{StepContext, Task}, bool, bool)"/> when the step body does
    /// not need <see cref="StepContext"/>.
    /// </summary>
    [DebuggerDisableUserUnhandledExceptions]
    public async Task RunStepAsync(string name, Func<Task> body, bool atMostOnce = false, bool recordStart = false)
    {
        ThrowIfRefused(nameof(RunStepAsync));
        name = NameSyntax.CanonicalizeDurable(name, nameof(name));
        ArgumentNullException.ThrowIfNull(body);
        MarkAtMostOnce(name, atMostOnce);

        await RunStepCoreAsync(name, _ => body(), atMostOnce, recordStart, CancellationToken);
    }

    /// <summary>
    /// Convenience overload of <see cref="RunStepAsync{TResult}(string, Func{StepContext, Task{TResult}}, bool, bool)"/> when
    /// the step body does not need <see cref="StepContext"/>.
    /// </summary>
    [DebuggerDisableUserUnhandledExceptions]
    public async Task<TResult> RunStepAsync<TResult>(
        string name,
        Func<Task<TResult>> body,
        bool atMostOnce = false,
        bool recordStart = false
    )
    {
        ThrowIfRefused(nameof(RunStepAsync));
        name = NameSyntax.CanonicalizeDurable(name, nameof(name));
        ArgumentNullException.ThrowIfNull(body);
        MarkAtMostOnce(name, atMostOnce);

        return await RunStepCoreAsync(name, _ => body(), atMostOnce, recordStart, CancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="body"/> as the durable step <paramref name="name"/> and commits what it writes on
    /// <see cref="DbStepContext.Transaction"/> together with the step's record: both are stored or neither is. A body that
    /// throws rolls everything back and fails the attempt, and a retry runs it again, so an effect outside the transaction
    /// carries <see cref="DbStepContext.IdempotencyKey"/>. Every call on this context throws inside the body. A commit that
    /// throws leaves the outcome unknown: it throws <see cref="OutcomeUnknownException"/> and ends the attempt, and the
    /// next one reads whether the step was stored.
    /// </summary>
    [DebuggerDisableUserUnhandledExceptions]
    public async Task RunDbStepAsync(string name, Func<DbStepContext, Task> body)
    {
        ThrowIfRefused(nameof(RunDbStepAsync));
        name = NameSyntax.CanonicalizeDurable(name, nameof(name));
        ArgumentNullException.ThrowIfNull(body);

        await RunDbStepCoreAsync(
            name,
            [DebuggerDisableUserUnhandledExceptions]
            async (step) =>
            {
                step.Enter();
                await body(step);
                return false;
            },
            storeResult: false,
            CancellationToken
        );
    }

    /// <summary>
    /// Result-returning variant of <see cref="RunDbStepAsync(string, Func{DbStepContext, Task})"/>: the result commits
    /// with the step's record, and a replay returns it as
    /// <see cref="RunStepAsync{TResult}(string, Func{StepContext, Task{TResult}}, bool, bool)"/> does.
    /// </summary>
    [DebuggerDisableUserUnhandledExceptions]
    public async Task<TResult> RunDbStepAsync<TResult>(string name, Func<DbStepContext, Task<TResult>> body)
    {
        ThrowIfRefused(nameof(RunDbStepAsync));
        name = NameSyntax.CanonicalizeDurable(name, nameof(name));
        ArgumentNullException.ThrowIfNull(body);

        return await RunDbStepCoreAsync(
            name,
            [DebuggerDisableUserUnhandledExceptions]
            async (step) =>
            {
                step.Enter();
                return await body(step);
            },
            storeResult: true,
            CancellationToken
        );
    }

    /// <summary>
    /// The commit of the database step <paramref name="step"/> threw <paramref name="cause"/>, so nothing in this
    /// attempt can tell whether the step was stored: the attempt is over, whatever its handler catches.
    /// </summary>
    private protected OutcomeUnknownException CommitUnknown(string step, Exception cause)
    {
        var unknown = new OutcomeUnknownException(
            $"The commit of database step '{step}' threw, so this attempt cannot tell whether the step was stored. "
                + "The next attempt reads its record.",
            cause
        );
        return Interlocked.CompareExchange(ref _unknownCommit, unknown, null) ?? unknown;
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
    /// The first statement of every call on this context, before the call writes anything. Refuses the call inside a
    /// database step's body, whose writes go on the step's transaction alone, and after a database step's commit did not
    /// answer, which ended the attempt. With <paramref name="suspends"/>, a call that can suspend the job is refused
    /// inside an at-most-once step's body too: the resume would replay the job from the top, where an at-most-once body
    /// never runs twice.
    /// </summary>
    private void ThrowIfRefused(string call, bool suspends = false)
    {
        if (DbStepContext.Running is { } dbStep)
        {
            throw new InvalidOperationException(
                $"{call} inside the database step '{dbStep.Name}' is refused: the body of a database step writes on the "
                    + "step's transaction only. Call it before or after the step."
            );
        }

        if (UnknownCommit is { } unknown)
        {
            throw new OutcomeUnknownException(unknown.Message, unknown);
        }

        if (suspends && _atMostOnceStep.Value is { } step)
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
    /// Subclass sink: runs the void step orchestration (body and record, after the start of a step that stores one). Returns
    /// normally on success; a body failure propagates, or for an at-most-once step becomes
    /// <see cref="StepFailedException"/>. The body is handed a <see cref="StepContext"/> keyed by the job's reset count.
    /// </summary>
    private protected abstract Task RunStepCoreAsync(
        string name,
        Func<StepContext, Task> body,
        bool atMostOnce,
        bool recordStart,
        CancellationToken ct
    );

    /// <summary>
    /// Subclass sink: result-returning step orchestration. Returns the (possibly replayed) result; throws as described on
    /// <see cref="RunStepCoreAsync(string, Func{StepContext, Task}, bool, bool, CancellationToken)"/>.
    /// </summary>
    private protected abstract Task<TResult> RunStepCoreAsync<TResult>(
        string name,
        Func<StepContext, Task<TResult>> body,
        bool atMostOnce,
        bool recordStart,
        CancellationToken ct
    );

    /// <summary>
    /// Subclass sink: database step orchestration. Runs the body, then writes the step's record on the transaction the
    /// body opened and commits both, or records alone when the body opened none. Returns the (possibly replayed) result,
    /// stored only with <paramref name="storeResult"/>; a body failure propagates after the rollback.
    /// </summary>
    private protected abstract Task<TResult> RunDbStepCoreAsync<TResult>(
        string name,
        Func<DbStepContext, Task<TResult>> body,
        bool storeResult,
        CancellationToken ct
    );
}
