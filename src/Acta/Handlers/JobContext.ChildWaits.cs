namespace Acta;

public abstract partial class JobContext
{
    /// <summary>
    /// Durable, replay-safe wait for a child enqueued by
    /// <see cref="EnqueueChildAsync{TInput}(string, TInput, Action{JobEnqueueOptionsBuilder})"/>, given what the enqueue
    /// answered, to reach a terminal status. Answers at once when the child has finished, and otherwise suspends this Job
    /// (budget-neutral) until the child's landing releases it. Never throws on a failed or cancelled child; branch on
    /// <see cref="JobOutcome.Succeeded"/>. The outcome is kept on this Job and outlives the child's purge, until a state
    /// reset clears it: a child that finished before one is answered by the next recovery pass.
    /// </summary>
    public async Task<JobOutcome> WaitChildAsync(EnqueueJobResponse child)
    {
        ThrowIfRefused(nameof(WaitChildAsync), suspends: true);
        ValidateChild(child, nameof(child));
        return (await WaitChildCoreAsync(await WithIdAsync(child), timeout: null)).Outcome;
    }

    /// <summary>
    /// Bounded twin of <see cref="WaitChildAsync(EnqueueJobResponse)"/>. The first pass stores
    /// <c>db_now + timeout</c> (whole seconds, rounded up, at least one) as the latch's expiration; a replay reuses that
    /// instant and never extends it. A child landing before the replayed wait settles the latch is still taken. A timeout
    /// never cancels this Job: the handler resumes with <see cref="JobOutcome.TimedOut"/> after Acta cancels the
    /// unfinished child and its subtree (<c>wait-timed-out</c>), free to compensate, start a replacement, or cancel itself.
    /// </summary>
    public async Task<JobOutcome> WaitChildAsync(EnqueueJobResponse child, TimeSpan timeout)
    {
        ThrowIfRefused(nameof(WaitChildAsync), suspends: true);
        ValidateChild(child, nameof(child));
        return (await WaitChildCoreAsync(await WithIdAsync(child), timeout)).Outcome;
    }

    /// <summary>
    /// Typed variant of <see cref="WaitChildAsync(EnqueueJobResponse)"/> for a <see cref="ChildJobHandle{TResult}"/>:
    /// waits for the child to reach a terminal status and reads its <typeparamref name="TResult"/> result from the
    /// execution whose landing settled the wait.
    /// </summary>
    public async Task<JobOutcome<TResult>> WaitChildAsync<TResult>(ChildJobHandle<TResult> child)
        where TResult : notnull
    {
        ThrowIfRefused(nameof(WaitChildAsync), suspends: true);
        ValidateChild(child, nameof(child));
        return await SettleChildAsync<TResult>(await WithIdAsync(child), timeout: null);
    }

    /// <summary>
    /// Bounded twin of <see cref="WaitChildAsync{TResult}(ChildJobHandle{TResult})"/>: on expiry the outcome reports
    /// <see cref="JobOutcome.TimedOut"/> with no value, and Acta cancels the child and its subtree.
    /// </summary>
    public async Task<JobOutcome<TResult>> WaitChildAsync<TResult>(ChildJobHandle<TResult> child, TimeSpan timeout)
        where TResult : notnull
    {
        ThrowIfRefused(nameof(WaitChildAsync), suspends: true);
        ValidateChild(child, nameof(child));
        return await SettleChildAsync<TResult>(await WithIdAsync(child), timeout);
    }

    /// <summary>
    /// Waits one child's latch, under <paramref name="timeout"/> when one is given, and answers its outcome beside the
    /// execution whose landing set the latch, whose result the typed wait reads; null when the latch names none or the
    /// wait timed out.
    /// </summary>
    private async Task<(JobOutcome Outcome, long? ExecutionNumber)> WaitChildCoreAsync(EnqueueJobResponse child, TimeSpan? timeout)
    {
        int? seconds = timeout is { } bound ? ToWaitTimeoutSeconds(bound) : null;
        var latch = seconds is null
            ? await WaitSignalCoreAsync(RaiseChildLatch.Name(child.JobRef.Value), CancellationToken)
            : await WaitSignalCoreAsync(RaiseChildLatch.Name(child.JobRef.Value), seconds, CancellationToken);
        return await ResolveChildWaitAsync(child, latch);
    }

    /// <summary>
    /// A landed child's outcome, or, for a timed-out wait, the child cancelled first. The parent has stopped waiting,
    /// so the child's work is no longer wanted: cancelling before the outcome is handed back means the handler never
    /// sees TimedOut while the subtree is still burning workers, and a replay re-runs a cancel that is a no-op on
    /// terminal rows. A child that landed terminal in the same instant as the expiry keeps the status it reached, while
    /// its outcome still reports Cancelled beside the timeout flag.
    /// </summary>
    private async Task<(JobOutcome Outcome, long? ExecutionNumber)> ResolveChildWaitAsync(
        EnqueueJobResponse child,
        SignalCheckpointState latch
    )
    {
        if (!latch.TimedOut)
        {
            var (status, executionNumber, failureMessage) = ChildOutcomeEnvelope.Parse(
                latch.Value ?? throw new InvalidOperationException($"Child latch for job {child.JobRef.Bare} carries no envelope.")
            );
            return (JobOutcome.Landed(child.JobId, child.JobRef, status, failureMessage), executionNumber);
        }

        await CancelTimedOutChildCoreAsync(child, CancellationToken);
        return (JobOutcome.Expired(child.JobId, child.JobRef, JobStatus.Cancelled), null);
    }

    /// <summary>
    /// The child with its id. A handle a step returned is read back from the step's record without one, since the stored
    /// JSON carries the ref alone, so its id is read by that ref.
    /// </summary>
    private async ValueTask<EnqueueJobResponse> WithIdAsync(EnqueueJobResponse child) => (await WithIdsAsync([child]))[0];

    /// <summary>Resolve replayed refs and check parentage before storing any latch or group deadline.</summary>
    private protected virtual ValueTask<IReadOnlyList<EnqueueJobResponse>> WithIdsAsync(IReadOnlyList<EnqueueJobResponse> children) =>
        ValueTask.FromResult(children);

    private static void ValidateChild(EnqueueJobResponse child, string paramName)
    {
        ArgumentNullException.ThrowIfNull(child, paramName);
        ArgumentOutOfRangeException.ThrowIfNegative(child.JobId, paramName);
        if (child.JobRef.Value == Guid.Empty)
        {
            throw new ArgumentException("A child's handle must carry its JobRef: the wait is named by it.", paramName);
        }
    }

    /// <summary>
    /// Subclass sink: cancel the timed-out <paramref name="child"/> and its non-terminal
    /// descendant subtree, so a wait the parent abandoned does not leave orphaned work running. Must be
    /// idempotent: a replayed handler re-enters the expired wait and calls this again, and a cancel of
    /// an already-terminal job is a no-op. The default does nothing, so a <see cref="JobContext"/>
    /// subclass that only records calls keeps working.
    /// </summary>
    private protected virtual Task CancelTimedOutChildCoreAsync(EnqueueJobResponse child, CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// The one home of the group deadline rule; every group API funnels through it, and a null timeout is unbounded.
    /// Every member's wait is bounded by the group's stored instant itself, so a member first reached after it times out
    /// in the same pass as the rest instead of suspending the parent once per member. The members are waited on in item
    /// order, so one that landed while an earlier one was asked for answers without suspending the parent, and a parent
    /// that never suspends is not replayed. Each outcome carries the execution whose landing set its latch, whose result
    /// a typed caller reads.
    /// </summary>
    private async Task<(JobOutcome Outcome, long? ExecutionNumber)[]> WaitChildGroupAsync(
        IReadOnlyList<EnqueueJobResponse> children,
        TimeSpan? timeout
    )
    {
        children = await WithIdsAsync(children);

        DateTime? deadlineAtUtc = null;
        if (timeout is { } bound)
        {
            // Whole seconds, rounded up, as a single child's bound is: a fraction of a second would be spent by the round
            // trip that stores it.
            deadlineAtUtc = await GetOrSetWaitDeadlineCoreAsync(
                GroupDeadlineName([.. children.Select(child => child.JobRef.Value)]),
                TimeSpan.FromSeconds(ToWaitTimeoutSeconds(bound)),
                CancellationToken
            );
        }

        var latchNames = new string[children.Count];
        for (var i = 0; i < children.Count; i++)
        {
            latchNames[i] = RaiseChildLatch.Name(children[i].JobRef.Value);
        }

        // Preload already-settled child latches for this group in one read when joining multiple children so landed
        // members resolve in memory without N wait_job_signal round-trips, while still iterating in caller order for
        // pending waits.
        var preloaded =
            children.Count >= 2
                ? await ListSetChildLatchesCoreAsync(latchNames.Distinct(StringComparer.Ordinal).ToArray(), CancellationToken)
                : null;
        var outcomes = new (JobOutcome Outcome, long? ExecutionNumber)[children.Count];
        for (var i = 0; i < children.Count; i++)
        {
            var latchName = latchNames[i];
            var latch =
                preloaded is not null && preloaded.TryGetValue(latchName, out var settled) ? settled
                : deadlineAtUtc is { } due ? await WaitSignalUntilCoreAsync(latchName, due, CancellationToken)
                : await WaitSignalCoreAsync(latchName, CancellationToken);
            outcomes[i] = await ResolveChildWaitAsync(children[i], latch);
        }
        return outcomes;
    }

    /// <summary>
    /// Reserved deadline checkpoint name: the children's refs hashed to a stable tail, under the <c>sys.</c> prefix user variables
    /// cannot take. Every replay gets the same refs back, from a child start that dedupes onto the same row or from a map's read of the
    /// children it started, so the name is stable, and two waits on the same children in one Job share the deadline on purpose. Each ref
    /// is its 32 hex digits and a dot, de-duplicated and in ordinal order, so the name is a property of the set: reordering them, or listing
    /// one twice on one replay, would otherwise mint a second deadline and a fresh budget. Caller order survives in the outcome array.
    /// </summary>
    internal static string GroupDeadlineName(IReadOnlyList<Guid> childJobRefs) =>
        GroupDeadlinePrefix
        + ShortHash(
            string.Concat(childJobRefs.Select(childJobRef => childJobRef.ToString("N") + ".").Distinct().Order(StringComparer.Ordinal))
        );

    /// <summary>
    /// Internal rather than private so the test host can find the checkpoint it has to rewind to stage a
    /// group expiry, off the one name that writes it.
    /// </summary>
    internal const string GroupDeadlinePrefix = "sys.wait-group.";

    /// <summary>
    /// Rejects a timeout too long to store before the first enqueue: a wrapper starts every child
    /// before it waits on any of them, so a rejection at wait time would leave enqueued children nothing is
    /// going to wait for. A null timeout is the unbounded overload and has nothing to check.
    /// </summary>
    private static void ValidateGroupTimeout(TimeSpan? timeout)
    {
        if (timeout is { } bound)
        {
            ToWaitTimeoutSeconds(bound);
        }
    }

    /// <summary>
    /// Subclass sink: returns the requested already-settled child latches of this job in one read, or null when no
    /// durable preload is available, so <see cref="WaitChildGroupAsync"/> skips per-child round-trips for landed children.
    /// </summary>
    private protected virtual Task<IReadOnlyDictionary<string, SignalCheckpointState>?> ListSetChildLatchesCoreAsync(
        IReadOnlyList<string> latchNames,
        CancellationToken ct
    ) => Task.FromResult<IReadOnlyDictionary<string, SignalCheckpointState>?>(null);

    /// <summary>
    /// Subclass sink: read the group's stored absolute deadline, writing <c>db_now + timeout</c> on the
    /// first call and returning the stored instant unchanged on every call after it (first-write-wins,
    /// the <see cref="GetOrSetVariableAsync{T}(string, Func{T})"/> shape). The default
    /// computes an instant from the host clock and stores nothing, so a <see cref="JobContext"/> subclass
    /// without durable storage keeps working; only a durable implementation makes the deadline survive a replay.
    /// </summary>
    private protected virtual Task<DateTime> GetOrSetWaitDeadlineCoreAsync(string name, TimeSpan timeout, CancellationToken ct) =>
        Task.FromResult(DateTime.UtcNow + timeout);
}
