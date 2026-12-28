using System.Collections.ObjectModel;
using System.Diagnostics;

namespace Acta;

public abstract partial class JobContext
{
    /// <summary>
    /// Enqueues a child job from a typed input, replay-safe: <paramref name="name"/> is the child's idempotency key,
    /// so a replay returns the existing child (<see cref="EnqueueJobAction.Deduplicated"/>); wait for it with <c>WaitChildAsync</c>.
    /// </summary>
    /// <param name="name">Stable kebab-case child name, unique among this Job's children.</param>
    /// <param name="input">Typed input resolved to a job route via the generated manifest.</param>
    /// <param name="configure">Optional enqueue options; the parent id and idempotency key are framework-set and win.</param>
    [DebuggerDisableUserUnhandledExceptions]
    public async Task<EnqueueJobResponse> EnqueueChildAsync<TInput>(
        string name,
        TInput input,
        Action<JobEnqueueOptionsBuilder>? configure = null
    )
        where TInput : notnull
    {
        ThrowIfRefused(nameof(EnqueueChildAsync));
        name = NameSyntax.CanonicalizeDurable(name, nameof(name));
        ArgumentNullException.ThrowIfNull(input);

        return await EnqueueChildCoreAsync(input, BuildChildOptions(name, configure), CancellationToken);
    }

    /// <summary>
    /// Raw-route variant of
    /// <see cref="EnqueueChildAsync{TInput}(string, TInput, Action{JobEnqueueOptionsBuilder})"/>
    /// for explicit
    /// (<paramref name="jobNamespace"/>, <paramref name="jobName"/>) targeting, including a namespace
    /// other than this Job's.
    /// </summary>
    [DebuggerDisableUserUnhandledExceptions]
    public async Task<EnqueueJobResponse> EnqueueChildAsync(
        string name,
        string jobNamespace,
        string jobName,
        JobPayload input = default,
        Action<JobEnqueueOptionsBuilder>? configure = null
    )
    {
        ThrowIfRefused(nameof(EnqueueChildAsync));
        name = NameSyntax.CanonicalizeDurable(name, nameof(name));
        var options = BuildChildOptions(name, configure);
        var request = new EnqueueJobRequest(
            jobNamespace,
            jobName,
            input,
            IdempotencyKey: options.IdempotencyKey,
            CorrelationKey: options.CorrelationKey,
            ConcurrencyKey: options.ConcurrencyKey,
            Priority: options.Priority,
            NextRunAtUtc: options.NextRunAtUtc,
            DelaySeconds: options.DelaySeconds,
            Tags: options.Tags,
            ParentJobId: JobId,
            TenantName: options.TenantName,
            OverrideParentTenant: options.OverrideParentTenant,
            Lane: options.Lane
        );

        return await EnqueueChildCoreAsync(request, CancellationToken);
    }

    /// <summary>
    /// A child's stored result, deserialized to <typeparamref name="TResult"/>, for a handler that expects one: read it
    /// after a wait answered the child Succeeded. Throws <see cref="InvalidOperationException"/> when the child has
    /// stored none; <see cref="TryGetChildResultAsync{TResult}(JobLookup)"/> reads one that may not exist, and states the rest.
    /// </summary>
    public async Task<TResult> GetChildResultAsync<TResult>(JobLookup child)
        where TResult : notnull
    {
        ThrowIfRefused(nameof(GetChildResultAsync));
        return await TryGetChildResultAsync<TResult>(child) is (true, var value)
            ? value!
            : throw new InvalidOperationException(
                $"Child {child.Named()} has no result: it has not succeeded, it stored none, or retention purged it. "
                    + "TryGetChildResultAsync reads a result that may not exist."
            );
    }

    /// <summary>
    /// Reads a child's stored result, deserialized to <typeparamref name="TResult"/>, and whether it has one:
    /// <c>Found</c> is false when the child stored none or was already purged by retention, which keeps a finished
    /// child until this job has finished and its own retention is due. Point-in-time and non-blocking; wait for the child
    /// first when ordering matters. Pass the <see cref="EnqueueJobResponse"/> the child's enqueue answered, read with no
    /// lookup, or the child's ref.
    /// </summary>
    public async Task<(bool Found, TResult? Value)> TryGetChildResultAsync<TResult>(JobLookup child)
    {
        ThrowIfRefused(nameof(TryGetChildResultAsync));
        if (child.Kind is JobLookupKind.IdempotencyKey or JobLookupKind.Permanent)
        {
            throw new ArgumentException(
                "A lookup by idempotency key or of a permanent job finds root jobs only, so it cannot name a child; pass what the child's enqueue answered, or the child's ref.",
                nameof(child)
            );
        }

        return await ReadChildResultCoreAsync<TResult>(child, executionNumber: null, CancellationToken);
    }

    /// <summary>
    /// Typed variant of <see cref="GetChildResultAsync{TResult}(JobLookup)"/> for a <see cref="ChildJobHandle{TResult}"/>:
    /// reads the child's stored result without repeating <typeparamref name="TResult"/>.
    /// </summary>
    public Task<TResult> GetChildResultAsync<TResult>(ChildJobHandle<TResult> child)
        where TResult : notnull
    {
        ThrowIfRefused(nameof(GetChildResultAsync));
        ArgumentNullException.ThrowIfNull(child);
        return GetChildResultAsync<TResult>((JobLookup)child);
    }

    /// <summary>
    /// Typed variant of <see cref="TryGetChildResultAsync{TResult}(JobLookup)"/> for a <see cref="ChildJobHandle{TResult}"/>:
    /// reads the child's stored result without repeating <typeparamref name="TResult"/>.
    /// </summary>
    public Task<(bool Found, TResult? Value)> TryGetChildResultAsync<TResult>(ChildJobHandle<TResult> child)
        where TResult : notnull
    {
        ThrowIfRefused(nameof(TryGetChildResultAsync));
        ArgumentNullException.ThrowIfNull(child);
        return TryGetChildResultAsync<TResult>((JobLookup)child);
    }

    /// <summary>
    /// Enqueues the named child and durably waits for its terminal outcome in one call, the child-level
    /// mirror of <c>IJobs.CallAsync</c>. Returned, never thrown; branch on the outcome or call
    /// <see cref="JobOutcome.ThrowIfFailed"/>. Waits this one child before returning: to fan out, enqueue
    /// every child first and wait for them with
    /// <see cref="WaitChildrenAsync(IReadOnlyList{EnqueueJobResponse})"/>.
    /// </summary>
    public async Task<JobOutcome> CallChildAsync<TInput>(string name, TInput input, Action<JobEnqueueOptionsBuilder>? configure = null)
        where TInput : notnull
    {
        ThrowIfRefused(nameof(CallChildAsync), suspends: true);
        return await SettleChildAsync(await EnqueueChildAsync(name, input, configure), timeout: null);
    }

    /// <summary>
    /// Bounded twin of
    /// <see cref="CallChildAsync{TInput}(string, TInput, Action{JobEnqueueOptionsBuilder})"/>:
    /// the child is started, then awaited under one stored expiration (<c>db_now + timeout</c>, whole seconds,
    /// at least one) that a replay reuses and never extends. On expiry the outcome reports
    /// <see cref="JobOutcome.TimedOut"/>, Acta cancels the child and its descendant subtree, and this Job resumes.
    /// </summary>
    public async Task<JobOutcome> CallChildAsync<TInput>(
        string name,
        TInput input,
        TimeSpan timeout,
        Action<JobEnqueueOptionsBuilder>? configure = null
    )
        where TInput : notnull
    {
        // Checked before the child is started, not when the wait reaches it: a rejected call must not
        // leave an enqueued child behind that nothing is going to wait for.
        ThrowIfRefused(nameof(CallChildAsync), suspends: true);
        ToWaitTimeoutSeconds(timeout);
        var child = await EnqueueChildAsync(name, input, configure);
        // One child needs no group deadline checkpoint: the latch's own stored expiration already is the one
        // persisted absolute instant, and a second copy of it could only drift.
        return await SettleChildAsync(child, timeout);
    }

    /// <summary>Waits a started child to its outcome, under <paramref name="timeout"/> when one is given.</summary>
    private async Task<JobOutcome> SettleChildAsync(EnqueueJobResponse child, TimeSpan? timeout) =>
        (await WaitChildCoreAsync(child, timeout)).Outcome;

    /// <summary>
    /// <see cref="SettleChildAsync(EnqueueJobResponse, TimeSpan?)"/> with the result a succeeded
    /// child stored, or none when it stored none.
    /// </summary>
    private async Task<JobOutcome<TResult>> SettleChildAsync<TResult>(EnqueueJobResponse child, TimeSpan? timeout)
        where TResult : notnull => await LandAsync<TResult>(child, await WaitChildCoreAsync(child, timeout));

    /// <summary>
    /// A waited child's outcome, on a success with what the execution whose landing set the latch stored, or the one the
    /// child holds when the latch names none: its result, or no value. A child that no longer holds that success was
    /// restarted or has run again, which cleared its result, and the throw retries this job, which then reads the child's
    /// next landing.
    /// </summary>
    private async Task<JobOutcome<TResult>> LandAsync<TResult>(EnqueueJobResponse child, (JobOutcome Outcome, long? ExecutionNumber) wait)
        where TResult : notnull
    {
        if (wait.Outcome.TimedOut)
        {
            return JobOutcome<TResult>.Expired(child.JobId, child.JobRef, wait.Outcome.Status);
        }

        if (!wait.Outcome.Succeeded)
        {
            return JobOutcome<TResult>.Landed(child.JobId, child.JobRef, wait.Outcome.Status, wait.Outcome.FailureMessage);
        }

        var (success, jobName) = await ReadChildSuccessCoreAsync<TResult>(child, wait.ExecutionNumber, CancellationToken);
        return success
            ?? throw new InvalidOperationException(
                $"Child job {child.JobRef.Bare}{(jobName is null ? "" : $" ('{jobName}')")} no longer holds the success its latch "
                    + "names: it was restarted or has run again since, which cleared its result. This job's retry reads the "
                    + "child's next landing."
            );
    }

    /// <summary>
    /// This job's correlation key, which a child enqueued with none of its own is given: the enqueue then knows a child
    /// that still has none inherits none.
    /// </summary>
    private protected virtual string? CorrelationKey => null;

    private JobEnqueueOptions BuildChildOptions(string name, Action<JobEnqueueOptionsBuilder>? configure)
    {
        JobEnqueueOptions? configured = null;
        if (configure is not null)
        {
            var builder = new JobEnqueueOptionsBuilder();
            configure(builder);
            configured = builder.Build();
        }

        return new JobEnqueueOptions
        {
            JobNamespace = configured?.JobNamespace,
            IdempotencyKey = name,
            CorrelationKey = configured?.CorrelationKey ?? CorrelationKey,
            ConcurrencyKey = configured?.ConcurrencyKey,
            Lane = configured?.Lane,
            Priority = configured?.Priority,
            Tags = configured?.Tags,
            NextRunAtUtc = configured?.NextRunAtUtc,
            DelaySeconds = configured?.DelaySeconds,
            ParentJobId = JobId,
            TenantName = configured?.TenantName,
            OverrideParentTenant = configured?.OverrideParentTenant ?? false,
        };
    }

    /// <summary>
    /// Subclass sink: typed child enqueue through the shared enqueue path. The options carry the
    /// framework-set parent id and idempotency key.
    /// </summary>
    private protected abstract Task<EnqueueJobResponse> EnqueueChildCoreAsync<TInput>(
        TInput input,
        JobEnqueueOptions options,
        CancellationToken ct
    )
        where TInput : notnull;

    /// <summary>
    /// Subclass sink: batch-enqueues a fan-out group's children under this job's parent fence. The default falls back
    /// to per-child <see cref="EnqueueChildCoreAsync{TInput}"/> so <see cref="JobContext"/> subclasses without durable
    /// storage keep working identically.
    /// </summary>
    private protected virtual async Task<IReadOnlyList<EnqueueJobResponse>> EnqueueChildBatchCoreAsync<TInput>(
        IReadOnlyList<(TInput Input, JobEnqueueOptions Options)> children,
        CancellationToken ct
    )
        where TInput : notnull
    {
        var started = new EnqueueJobResponse[children.Count];
        for (var i = 0; i < children.Count; i++)
        {
            started[i] = await EnqueueChildCoreAsync(children[i].Input, children[i].Options, ct);
        }
        return started;
    }

    /// <summary>
    /// Subclass sink: raw-route child enqueue through the shared enqueue path.
    /// </summary>
    private protected abstract Task<EnqueueJobResponse> EnqueueChildCoreAsync(EnqueueJobRequest request, CancellationToken ct);

    /// <summary>
    /// Subclass sink: read and deserialize the result <paramref name="executionNumber"/> of the child stored, or its
    /// latest execution's when null. <c>Stored</c> is false when no job matches or that execution has no result row.
    /// </summary>
    private protected abstract Task<(bool Stored, TResult? Value)> ReadChildResultCoreAsync<TResult>(
        JobLookup child,
        long? executionNumber,
        CancellationToken ct
    );

    /// <summary>
    /// Subclass sink: the success of the child's execution <paramref name="executionNumber"/>, or of the one it holds now
    /// when null, with its result or no value; no success, beside the child's job name when known, once the child no
    /// longer holds it. The default answers the stored result alone, so a subclass without durable storage keeps working.
    /// </summary>
    private protected virtual async Task<(JobOutcome<TResult>? Success, string? JobName)> ReadChildSuccessCoreAsync<TResult>(
        EnqueueJobResponse child,
        long? executionNumber,
        CancellationToken ct
    )
        where TResult : notnull =>
        await ReadChildResultCoreAsync<TResult>(child, executionNumber, ct) is (true, { } value)
            ? (JobOutcome<TResult>.Landed(child.JobId, child.JobRef, value), null)
            : (null, null);

    /// <summary>
    /// Subclass sink: the results the children's executions stored, by job id, in one read. A child the answer leaves out
    /// is read alone through <see cref="ReadChildSuccessCoreAsync{TResult}"/>, and the default answers none.
    /// </summary>
    private protected virtual Task<IReadOnlyDictionary<long, TResult>> ReadChildResultsCoreAsync<TResult>(
        IReadOnlyList<(long JobId, long ExecutionNumber)> executions,
        CancellationToken ct
    )
        where TResult : notnull => Task.FromResult<IReadOnlyDictionary<long, TResult>>(ReadOnlyDictionary<long, TResult>.Empty);
}
