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
    /// <param name="ct">Cancellation; linked with the per-attempt <see cref="CancellationToken"/>.</param>
    [DebuggerDisableUserUnhandledExceptions]
    public async Task<EnqueueJobResponse> EnqueueChildAsync<TInput>(
        string name,
        TInput input,
        Action<JobEnqueueOptionsBuilder>? configure = null,
        CancellationToken ct = default
    )
        where TInput : notnull
    {
        name = NameSyntax.CanonicalizeDurable(name, nameof(name));
        ArgumentNullException.ThrowIfNull(input);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, CancellationToken);
        return await EnqueueChildCoreAsync(input, BuildChildOptions(name, configure), linked.Token);
    }

    /// <summary>
    /// <see cref="EnqueueChildAsync{TInput}(string, TInput, Action{JobEnqueueOptionsBuilder}, CancellationToken)"/> with
    /// <paramref name="ct"/> in the third position: no <c>configure</c>, no named <c>ct: ct</c>.
    /// </summary>
    /// <param name="name">Stable kebab-case child name, unique among this Job's children.</param>
    /// <param name="input">Typed input resolved to a job route via the generated manifest.</param>
    /// <param name="ct">Cancellation; linked with the per-attempt <see cref="CancellationToken"/>.</param>
    public Task<EnqueueJobResponse> EnqueueChildAsync<TInput>(string name, TInput input, CancellationToken ct)
        where TInput : notnull => EnqueueChildAsync(name, input, configure: null, ct: ct);

    /// <summary>
    /// Raw-route variant of
    /// <see cref="EnqueueChildAsync{TInput}(string, TInput, Action{JobEnqueueOptionsBuilder}, CancellationToken)"/>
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
        Action<JobEnqueueOptionsBuilder>? configure = null,
        CancellationToken ct = default
    )
    {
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

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, CancellationToken);
        return await EnqueueChildCoreAsync(request, linked.Token);
    }

    /// <summary>
    /// A child's stored result, deserialized to <typeparamref name="TResult"/>, for a handler that expects one: read it
    /// after a wait answered the child Succeeded. Throws <see cref="InvalidOperationException"/> when the child has
    /// stored none; <see cref="TryGetChildResultAsync{TResult}"/> reads one that may not exist, and states the rest.
    /// </summary>
    public async Task<TResult> GetChildResultAsync<TResult>(JobLookup child, CancellationToken ct = default)
        where TResult : notnull =>
        await TryGetChildResultAsync<TResult>(child, ct) is (true, var value)
            ? value!
            : throw new InvalidOperationException(
                $"Child {child.Named()} has no result: it has not succeeded, it stored none, or retention purged it. "
                    + "TryGetChildResultAsync reads a result that may not exist."
            );

    /// <summary>
    /// Reads a child's stored result, deserialized to <typeparamref name="TResult"/>, and whether it has one:
    /// <c>Found</c> is false when the child stored none or was already purged by retention, which keeps a finished
    /// child until this job has finished and its own retention is due. Point-in-time and non-blocking; wait for the child
    /// first when ordering matters. Pass the <see cref="EnqueueJobResponse"/> the child's enqueue answered, read with no
    /// lookup, or the child's ref.
    /// </summary>
    public async Task<(bool Found, TResult? Value)> TryGetChildResultAsync<TResult>(JobLookup child, CancellationToken ct = default)
    {
        if (child.Kind == JobLookupKind.IdempotencyKey)
        {
            throw new ArgumentException(
                "A lookup by idempotency key finds root jobs only, so it cannot name a child; pass what the child's enqueue answered, or the child's ref.",
                nameof(child)
            );
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, CancellationToken);
        return await ReadChildResultCoreAsync<TResult>(child, executionNumber: null, linked.Token);
    }

    /// <summary>
    /// Enqueues the named child and durably waits for its terminal outcome in one call, the child-level
    /// mirror of <c>IJobs.CallAsync</c>. Returned, never thrown; branch on the outcome or call
    /// <see cref="JobOutcome.ThrowIfFailed"/>. Waits this one child before returning: to fan out, enqueue
    /// every child first and wait for them with
    /// <see cref="WaitChildrenAsync(IReadOnlyList{EnqueueJobResponse}, CancellationToken)"/>.
    /// </summary>
    public async Task<JobOutcome> CallChildAsync<TInput>(
        string name,
        TInput input,
        Action<JobEnqueueOptionsBuilder>? configure = null,
        CancellationToken ct = default
    )
        where TInput : notnull
    {
        ThrowIfInAtMostOnceStep(nameof(CallChildAsync));
        return await SettleChildAsync(await EnqueueChildAsync(name, input, configure, ct), timeout: null, ct);
    }

    /// <summary>
    /// Convenience overload of
    /// <see cref="CallChildAsync{TInput}(string, TInput, Action{JobEnqueueOptionsBuilder}, CancellationToken)"/>:
    /// <paramref name="ct"/> takes the third position when no <c>configure</c> override is
    /// needed, instead of requiring the named <c>ct: ct</c> form. Equivalent to <c>configure: null</c>.
    /// </summary>
    public Task<JobOutcome> CallChildAsync<TInput>(string name, TInput input, CancellationToken ct)
        where TInput : notnull => CallChildAsync(name, input, configure: null, ct: ct);

    /// <summary>
    /// Bounded twin of
    /// <see cref="CallChildAsync{TInput}(string, TInput, Action{JobEnqueueOptionsBuilder}, CancellationToken)"/>:
    /// the child is started, then awaited under one stored expiration (<c>db_now + timeout</c>, whole seconds,
    /// at least one) that a replay reuses and never extends. On expiry the outcome reports
    /// <see cref="JobOutcome.TimedOut"/>, Acta cancels the child and its descendant subtree, and this Job resumes.
    /// </summary>
    public async Task<JobOutcome> CallChildAsync<TInput>(
        string name,
        TInput input,
        TimeSpan timeout,
        Action<JobEnqueueOptionsBuilder>? configure = null,
        CancellationToken ct = default
    )
        where TInput : notnull
    {
        // Checked before the child is started, not when the wait reaches it: a rejected call must not
        // leave an enqueued child behind that nothing is going to wait for.
        ThrowIfInAtMostOnceStep(nameof(CallChildAsync));
        ToWaitTimeoutSeconds(timeout);
        var child = await EnqueueChildAsync(name, input, configure, ct);
        // One child needs no group deadline checkpoint: the latch's own stored expiration already is the one
        // persisted absolute instant, and a second copy of it could only drift.
        return await SettleChildAsync(child, timeout, ct);
    }

    /// <summary>
    /// Convenience overload of
    /// <see cref="CallChildAsync{TInput}(string, TInput, TimeSpan, Action{JobEnqueueOptionsBuilder}, CancellationToken)"/>:
    /// <paramref name="ct"/> takes the fourth position when no <c>configure</c> override is
    /// needed, instead of requiring the named <c>ct: ct</c> form. Equivalent to <c>configure: null</c>.
    /// </summary>
    public Task<JobOutcome> CallChildAsync<TInput>(string name, TInput input, TimeSpan timeout, CancellationToken ct)
        where TInput : notnull => CallChildAsync(name, input, timeout, configure: null, ct: ct);

    /// <summary>Waits a started child to its outcome, under <paramref name="timeout"/> when one is given.</summary>
    private async Task<JobOutcome> SettleChildAsync(EnqueueJobResponse child, TimeSpan? timeout, CancellationToken ct) =>
        (await WaitChildCoreAsync(child, timeout, ct)).Outcome;

    /// <summary>
    /// <see cref="SettleChildAsync(EnqueueJobResponse, TimeSpan?, CancellationToken)"/> with the result a succeeded
    /// child stored, or none when it stored none.
    /// </summary>
    private async Task<JobOutcome<TResult>> SettleChildAsync<TResult>(EnqueueJobResponse child, TimeSpan? timeout, CancellationToken ct)
        where TResult : notnull => await LandAsync<TResult>(child, await WaitChildCoreAsync(child, timeout, ct), ct);

    /// <summary>
    /// A waited child's outcome, on a success with what the execution whose landing set the latch stored, or the one the
    /// child holds when the latch names none: its result, or no value. A child that no longer holds that success was
    /// restarted or has run again, which cleared its result, and the throw retries this job, which then reads the child's
    /// next landing.
    /// </summary>
    private async Task<JobOutcome<TResult>> LandAsync<TResult>(
        EnqueueJobResponse child,
        (JobOutcome Outcome, long? ExecutionNumber) wait,
        CancellationToken ct
    )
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

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, CancellationToken);
        var (success, jobName) = await ReadChildSuccessCoreAsync<TResult>(child, wait.ExecutionNumber, linked.Token);
        return success
            ?? throw new InvalidOperationException(
                $"Child job {child.JobRef.Bare}{(jobName is null ? "" : $" ('{jobName}')")} no longer holds the success its latch "
                    + "names: it was restarted or has run again since, which cleared its result. This job's retry reads the "
                    + "child's next landing."
            );
    }

    /// <summary>
    /// Enqueues a fan-out group's child under <paramref name="key"/>, <c>{group}/{item}</c>, with the group's options. No
    /// child name holds a <c>/</c>, so a group's children share a key with no other group's and with no child the handler
    /// named itself.
    /// </summary>
    internal async Task<EnqueueJobResponse> EnqueueGroupChildAsync<TInput>(
        string key,
        TInput input,
        Action<JobEnqueueOptionsBuilder>? configure,
        CancellationToken ct
    )
        where TInput : notnull
    {
        ArgumentNullException.ThrowIfNull(input);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, CancellationToken);
        return await EnqueueChildCoreAsync(input, BuildChildOptions(key, configure), linked.Token);
    }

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
            CorrelationKey = configured?.CorrelationKey,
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
}
