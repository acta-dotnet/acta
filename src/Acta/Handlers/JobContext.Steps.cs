using System.Diagnostics;

namespace Acta;

public abstract partial class JobContext
{
    private OutcomeUnknownException? _unknownCommit;

    /// <summary>
    /// The first error committing a step in this attempt. Every later call on this context throws
    /// it again, and the worker fails the attempt of a handler that returned after it.
    /// </summary>
    internal OutcomeUnknownException? UnknownCommit => Volatile.Read(ref _unknownCommit);

    /// <summary>
    /// Replays a stored success by name. An overlapping call throws <see cref="StepFailedException"/>.
    /// A retry or wait can repeat the body. Send <see cref="StepContext.IdempotencyKey"/> with outside effects.
    /// <paramref name="recordStart"/> stores a pending start. <paramref name="atMostOnce"/> always stores it, refuses
    /// suspension and fails a throwing body. A start without an outcome interrupts re-entry under that flag.
    /// Ask for GetDbContextAsync first with EF Core. From the first database ask, job operations throw InvalidOperationException.
    /// Earlier writes stand. Writes on the step's transaction commit with its record.
    /// </summary>
    [DebuggerDisableUserUnhandledExceptions]
    public async Task RunStepAsync(string name, Func<StepContext, Task> body, bool atMostOnce = false, bool recordStart = false)
    {
        ThrowIfRefused(nameof(RunStepAsync));
        name = NameSyntax.CanonicalizeDurable(name, nameof(name));
        ArgumentNullException.ThrowIfNull(body);

        await RunStepCoreAsync(name, body, atMostOnce, recordStart, CancellationToken);
    }

    /// <summary>
    /// Like <see cref="RunStepAsync(string, Func{StepContext, Task}, bool, bool)"/>. Return a finished value.
    /// Replay returns the stored result without running the body, or throws <see cref="StepResultContractMismatchException"/>
    /// if it no longer fits. Null replays as null. An unstorable result throws <see cref="StepFailedException"/>.
    /// Ask for GetDbContextAsync first with EF Core. From the first database ask, do only database work.
    /// Writes on the step's transaction commit with its result. A commit error ends the attempt with
    /// <see cref="OutcomeUnknownException"/>.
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

        return await RunStepCoreAsync(name, _ => body(), atMostOnce, recordStart, CancellationToken);
    }

    /// <summary>
    /// The commit of step <paramref name="step"/> threw <paramref name="cause"/>, so nothing in this
    /// attempt can tell whether the step was stored: the attempt is over, whatever its handler catches.
    /// </summary>
    private protected OutcomeUnknownException CommitUnknown(string step, Exception cause)
    {
        var unknown = new OutcomeUnknownException(
            $"The commit of step '{step}' threw. This attempt cannot tell whether the step was stored. A later attempt would check its record. {cause.Message}",
            cause
        )
        {
            StepName = step,
        };
        return Interlocked.CompareExchange(ref _unknownCommit, unknown, null) ?? unknown;
    }

    /// <summary>
    /// The first statement of every call on this context, before the call writes anything. Refuses the call inside a
    /// step from its first database ask, and for the rest of an attempt whose commit did not answer.
    /// A suspension would replay the job, so an at-most-once body refuses it even before the first ask.
    /// </summary>
    private void ThrowIfRefused(string call, bool suspends = false)
    {
        if (StepContext.Transactional is { } current)
        {
            throw new InvalidOperationException(
                $"{call} inside step '{current.Name}' is refused after the first database ask. Use the "
                    + "step's transaction only. Move this call before the ask or after the step."
            );
        }

        if (UnknownCommit is { } unknown)
        {
            throw new OutcomeUnknownException(unknown.Message, unknown);
        }

        if (suspends && StepContext.AtMostOnce is { } step)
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
    /// <see cref="StepFailedException"/>.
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
}
