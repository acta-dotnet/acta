namespace Acta;

public abstract partial class JobContext
{
    /// <summary>
    /// Durable, replay-safe wait for a child enqueued by
    /// <see cref="EnqueueChildAsync{TInput}(string, TInput, Action{JobEnqueueOptionsBuilder}, CancellationToken)"/>, given
    /// what the enqueue answered, to reach a terminal status. Returns the child's terminal outcome immediately when it
    /// already finished; otherwise suspends this Job (budget-neutral) until the child's terminal landing releases it.
    /// Never throws on a failed or cancelled child; branch on <see cref="JobOutcome.Succeeded"/>.
    /// The outcome latch lives on this Job and survives the child row's retention purge.
    /// </summary>
    public async Task<JobOutcome> WaitChildAsync(EnqueueJobResponse child, CancellationToken ct = default)
    {
        ThrowIfInAtMostOnceStep(nameof(WaitChildAsync));
        ValidateChild(child, nameof(child));
        return (await WaitChildCoreAsync(child, timeout: null, ct)).Outcome;
    }

    /// <summary>
    /// Bounded twin of <see cref="WaitChildAsync(EnqueueJobResponse, CancellationToken)"/>. The first pass stores
    /// <c>db_now + timeout</c> (whole seconds, rounded up, at least one) as the latch's expiration; a replay reuses that
    /// instant and never extends it. A child landing before the replayed wait settles the latch is still taken. A timeout
    /// never cancels this Job: the handler resumes with <see cref="JobOutcome.TimedOut"/> after Acta cancels the
    /// unfinished child and its subtree (<c>wait-timed-out</c>), free to compensate, start a replacement, or cancel itself.
    /// </summary>
    public async Task<JobOutcome> WaitChildAsync(EnqueueJobResponse child, TimeSpan timeout, CancellationToken ct = default)
    {
        ThrowIfInAtMostOnceStep(nameof(WaitChildAsync));
        ValidateChild(child, nameof(child));
        return (await WaitChildCoreAsync(child, timeout, ct)).Outcome;
    }

    /// <summary>
    /// Waits one child's latch, under <paramref name="timeout"/> when one is given, and answers its outcome beside the
    /// execution whose landing set the latch, whose result the typed wait reads; null when the latch names none or the
    /// wait timed out.
    /// </summary>
    private async Task<(JobOutcome Outcome, long? ExecutionNumber)> WaitChildCoreAsync(
        EnqueueJobResponse child,
        TimeSpan? timeout,
        CancellationToken ct
    )
    {
        int? seconds = timeout is { } bound ? ToWaitTimeoutSeconds(bound) : null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, CancellationToken);
        await CheckChildLedgerCoreAsync(child, linked.Token);
        var latch = seconds is null
            ? await WaitSignalCoreAsync(RaiseChildLatch.Name(child.JobRef.Value), linked.Token)
            : await WaitSignalCoreAsync(RaiseChildLatch.Name(child.JobRef.Value), seconds, linked.Token);
        return await ResolveChildWaitAsync(child, latch, linked.Token);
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
        SignalCheckpointState latch,
        CancellationToken ct
    )
    {
        if (!latch.TimedOut)
        {
            var (status, executionNumber, failureMessage) = ChildOutcomeEnvelope.Parse(
                latch.Value ?? throw new InvalidOperationException($"Child latch for job {child.JobRef.Bare} carries no envelope.")
            );
            return (JobOutcome.Landed(child.JobId, child.JobRef, status, failureMessage), executionNumber);
        }

        await CancelTimedOutChildCoreAsync(child, ct);
        return (JobOutcome.Expired(child.JobId, child.JobRef, JobStatusCode.Cancelled), null);
    }

    private static void ValidateChild(EnqueueJobResponse child, string paramName)
    {
        ArgumentNullException.ThrowIfNull(child, paramName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(child.JobId, paramName);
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
    /// Subclass sink: refuse a child whose ref is addressed to another ledger, before any latch or deadline of its wait is
    /// stored. The default checks nothing, so a <see cref="JobContext"/> subclass without a ledger keeps working.
    /// </summary>
    private protected virtual Task CheckChildLedgerCoreAsync(EnqueueJobResponse child, CancellationToken ct) => Task.CompletedTask;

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
        TimeSpan? timeout,
        CancellationToken ct
    )
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, CancellationToken);
        foreach (var child in children)
        {
            await CheckChildLedgerCoreAsync(child, linked.Token);
        }

        DateTime? deadlineAtUtc = null;
        if (timeout is { } bound)
        {
            // Whole seconds, rounded up, as a single child's bound is: a fraction of a second would be spent by the round
            // trip that stores it.
            deadlineAtUtc = await GetOrSetWaitDeadlineCoreAsync(
                GroupDeadlineName([.. children.Select(child => child.JobRef.Value)]),
                TimeSpan.FromSeconds(ToWaitTimeoutSeconds(bound)),
                linked.Token
            );
        }

        var outcomes = new (JobOutcome Outcome, long? ExecutionNumber)[children.Count];
        for (var i = 0; i < children.Count; i++)
        {
            var latch = deadlineAtUtc is { } due
                ? await WaitSignalUntilCoreAsync(RaiseChildLatch.Name(children[i].JobRef.Value), due, linked.Token)
                : await WaitSignalCoreAsync(RaiseChildLatch.Name(children[i].JobRef.Value), linked.Token);
            outcomes[i] = await ResolveChildWaitAsync(children[i], latch, linked.Token);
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
    /// Subclass sink: read the group's stored absolute deadline, writing <c>db_now + timeout</c> on the
    /// first call and returning the stored instant unchanged on every call after it (first-write-wins,
    /// the <see cref="GetOrSetVariableAsync{T}(string, Func{T}, CancellationToken)"/> shape). The default
    /// computes an instant from the host clock and stores nothing, so a <see cref="JobContext"/> subclass
    /// without durable storage keeps working; only a durable implementation makes the deadline survive a replay.
    /// </summary>
    private protected virtual Task<DateTime> GetOrSetWaitDeadlineCoreAsync(string name, TimeSpan timeout, CancellationToken ct) =>
        Task.FromResult(DateTime.UtcNow + timeout);
}
