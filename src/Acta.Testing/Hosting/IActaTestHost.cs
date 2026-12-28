namespace Acta.Testing;

/// <summary>
/// A running Acta runtime for tests: enqueue jobs, drive them deterministically with
/// <see cref="RunOnceAsync(JobLookup, CancellationToken)"/>, and assert through the <see cref="Jobs"/> read surface. Provider-agnostic:
/// the integrator wires their own <c>UseSqlServer</c> / <c>UsePostgres</c> in the start callback.
/// </summary>
public interface IActaTestHost : IAsyncDisposable
{
    /// <summary>
    /// The schema this host's runtime targets. On SQLite, which has no schemas, it is the prefix of every Acta table name
    /// (<c>acta_jobs</c> in <c>main</c>), not a qualifier.
    /// </summary>
    string Schema { get; }

    /// <summary>The built service provider: escape hatch for resolving anything the runtime registered.</summary>
    IServiceProvider Services { get; }

    /// <summary>The public surface: enqueue, the job reads and controls, and every other group.</summary>
    IJobs Jobs { get; }

    /// <summary>Claim + execute at most one job in <paramref name="jobNamespace"/>; returns what happened.</summary>
    Task<ActaRunStatus> RunOnceAsync(string jobNamespace, CancellationToken ct = default);

    /// <summary>
    /// Claim + execute the specific <paramref name="job"/>, retrying a transient claim miss under parallel load.
    /// The enqueue's <see cref="JobHandle"/> or <see cref="EnqueueJobResponse"/> and a <see cref="JobRef"/> convert
    /// to the lookup, as for every <see cref="IJobs"/> call. Multi-worker hosts route by the job's own namespace.
    /// A ref or idempotency key that matches no job throws, here and in every helper that takes a lookup.
    /// </summary>
    Task<ActaRunStatus> RunOnceAsync(JobLookup job, CancellationToken ct = default);

    /// <summary>
    /// Repeatedly claims and runs ready work across all registered worker namespaces until no namespace claims a job,
    /// returning the number of non-empty ticks executed. Throws if work remains claimable after <paramref name="maxTicks"/>.
    /// </summary>
    Task<int> DrainAsync(int maxTicks = 100, CancellationToken ct = default);

    /// <summary>
    /// Drives <paramref name="job"/> and any ready work (such as child jobs) across registered worker namespaces until
    /// <paramref name="job"/> reaches a finished status, returning its final <see cref="GetJobResponse"/>.
    /// </summary>
    Task<GetJobResponse> RunToCompletionAsync(JobLookup job, int maxTicks = 100, CancellationToken ct = default);

    /// <summary>Run one framework recovery pass for <paramref name="jobNamespace"/>.</summary>
    Task<ActaRecoveryReport> RunRecoveryOnceAsync(string jobNamespace, CancellationToken ct = default);

    /// <summary>
    /// Move whichever due instant <paramref name="job"/> is currently parked on into the past: an active bounded
    /// group, child, or signal wait expiration, a pending durable sleep timer, or <c>next_run_at_utc</c> on a delayed,
    /// retrying, rescheduled, or bounced job. Throws when <paramref name="job"/> is parked on an unbounded wait.
    /// </summary>
    Task ForceDueAsync(JobLookup job, CancellationToken ct = default);

    /// <summary>Move the job's next-run instant into the past without otherwise changing its state.</summary>
    Task ForceJobDueAsync(JobLookup job, CancellationToken ct = default);

    /// <summary>Move the next pending timer checkpoint, or the named pending timer, into the past.</summary>
    Task ForceTimerDueAsync(JobLookup job, string? name = null, CancellationToken ct = default);

    /// <summary>
    /// Move a bounded signal or child wait's stored expiration, and the job's next-run instant, into
    /// the past so the next tick claims the Suspended job and resolves the wait as timed out. Throws
    /// when the named wait (or any pending wait) carries no expiration, because an unbounded wait can
    /// never time out and a silent no-op would look like a passing test.
    /// </summary>
    Task ForceWaitTimeoutDueAsync(JobLookup job, string? name = null, CancellationToken ct = default);

    /// <summary>
    /// The group twin of <see cref="ForceWaitTimeoutDueAsync"/>: move the job's stored group wait
    /// deadline, every child latch it has armed, and the job's next-run instant into the past, so the
    /// next tick claims the Suspended job and the group resolves timed out. A group spends one stored
    /// deadline rather than one per latch, so rewinding the latches alone would leave a member armed
    /// after the rewind counting down from a fresh budget. Takes no wait name because the deadline is
    /// the group's, not any one child's. Throws when the job stores no group deadline, because an
    /// unbounded group wait can never time out and a silent no-op would look like a passing test.
    /// </summary>
    Task ForceGroupWaitTimeoutDueAsync(JobLookup job, CancellationToken ct = default);

    /// <summary>Expire the current execution lease for a claimed job.</summary>
    Task ExpireExecutionLeaseAsync(JobLookup job, CancellationToken ct = default);

    /// <summary>
    /// Make the job <paramref name="age"/> old by the database's clock, so the next attempt finds it past the
    /// <c>Deadline</c> that counts from its creation. Only the creation moves, and with it the deadline and
    /// <c>ctx.CreatedAtUtc</c>: the due instant, the retention and the place in a lane stay, and an attempt that already
    /// runs keeps the deadline it started with. A permanent job carries no whole-job deadline, so its age ends none of
    /// its firings.
    /// </summary>
    Task ForceJobAgeAsync(JobLookup job, TimeSpan age, CancellationToken ct = default) => throw NotForwarded(nameof(ForceJobAgeAsync));

    /// <summary>
    /// Store <paramref name="value"/> as the job's variable <paramref name="name"/>, so the next attempt reads it as one its
    /// handler set with <c>ctx.SetVariableAsync</c>; null removes the variable. The job is any that is not executing, a
    /// finished one or a permanent job between firings included; while an attempt runs, its variables are the handler's and
    /// the call throws. Nothing but the variable changes, and no event is recorded.
    /// </summary>
    Task SetVariableAsync<T>(JobLookup job, string name, T value, CancellationToken ct = default) =>
        throw NotForwarded(nameof(SetVariableAsync));

    /// <summary>
    /// Move the schedule's next occurrence and its next evaluation to moments ago, inside the misfire grace,
    /// so the next <see cref="AdmitOnceAsync"/> admits it under its own policy. A paused schedule stays paused, and one with a
    /// start or end bound admits nothing, since only the instants its expression gives count for it;
    /// throws when the schedule does not exist, and for a schedule bound to a calendar, which admits only the
    /// instants the calendar allows: trigger the schedule immediately with <see cref="ISchedules.TriggerAsync"/>.
    /// </summary>
    Task ForceScheduleDueAsync(ScheduleLookup schedule, CancellationToken ct = default);

    /// <summary>
    /// Run one admission pass over <paramref name="jobNamespace"/>: every schedule that is due is evaluated, and
    /// what the policies select is admitted, a permanent job from <c>Idle</c> to <c>Ready</c> or a fresh root per
    /// occurrence, for <see cref="RunOnceAsync(JobLookup, CancellationToken)"/> to run. The host runs no admitter
    /// loop, so a scheduled job fires only through this and <see cref="RunScheduleOnceAsync"/>.
    /// </summary>
    Task<ActaAdmissionReport> AdmitOnceAsync(string jobNamespace, CancellationToken ct = default);

    /// <summary>
    /// Fire one schedule as the admitter does and run the firing's job once: the schedule is made due, admitted alone, so
    /// every other due schedule stays due, and answered as the job stands after that one attempt, the occurrence's fresh
    /// root or the permanent job. <c>ctx.TriggeringSchedules</c> names the schedule, where a firing made by
    /// <see cref="ISchedules.TriggerAsync"/> names none. Throws where <see cref="ForceScheduleDueAsync"/> does, when the
    /// schedule admits nothing, such as a paused one or one with a start or end bound, and when the handler did not run.
    /// </summary>
    Task<GetJobResponse> RunScheduleOnceAsync(ScheduleLookup schedule, CancellationToken ct = default) =>
        throw NotForwarded(nameof(RunScheduleOnceAsync));

    /// <summary>What a member with a default body throws on a class of the application's own that does not implement it.</summary>
    private NotSupportedException NotForwarded(string member) =>
        new($"{GetType().Name} does not implement IActaTestHost.{member}: forward it to the host ActaTestHost.StartAsync returned.");
}

/// <summary>
/// Coarse outcome of one <see cref="IActaTestHost.RunOnceAsync(JobLookup, CancellationToken)"/> tick: the public mirror of the
/// runtime's internal run outcome, so integrators can assert on what a single drive did.
/// </summary>
public enum ActaRunStatus : byte
{
    /// <summary>Uninitialized tick outcome.</summary>
    Unspecified = 0,

    /// <summary>
    /// Nothing was claimable this tick (no Ready job, or a claim lost its row before start), or the tick's attempt was
    /// superseded: its lease expired and recovery took the job back, so its completion settled nothing.
    /// </summary>
    NothingClaimed = 1,

    /// <summary>
    /// A job ran to terminal <c>Succeeded</c>; a permanent job's success settles its firing and returns the job to
    /// <c>Idle</c> for its next admission.
    /// </summary>
    Succeeded = 2,

    /// <summary>
    /// A job settled <c>Cancelled</c>: its handler called <c>CancelAsync</c>, a strict deadline expired, or a retired
    /// definition's job was cancelled on claim.
    /// </summary>
    Cancelled = 3,

    /// <summary>
    /// A job ran and settled terminal <c>Failed</c>: its budget spent, a non-retryable exception, or <c>FailAsync</c>.
    /// A permanent job's firing that fails terminally reports this too, returning the job to <c>Idle</c> unless <c>FailAsync</c>
    /// or an uncaught <c>StepInterruptedException</c> stopped it.
    /// </summary>
    Failed = 4,

    /// <summary>
    /// An attempt failed (unhandled exception, execution timeout, or aborted attempt) with retry budget remaining,
    /// charging a failure and re-arming <c>Ready</c> with a backoff delay.
    /// </summary>
    Retrying = 5,

    /// <summary>
    /// The handler parked on a durable sleep (<c>SleepAsync</c> / <c>SleepUntilAsync</c>), a signal wait, or a child wait.
    /// </summary>
    Suspended = 6,

    /// <summary>
    /// The handler parked the job in <c>Paused</c> via <c>PauseAsync</c>.
    /// </summary>
    Paused = 7,

    /// <summary>
    /// The handler explicitly re-armed the job to <c>Ready</c> via <c>RescheduleAsync</c> or <c>RescheduleUntilAsync</c>.
    /// </summary>
    Rescheduled = 8,

    /// <summary>
    /// The claim re-armed to <c>Ready</c> without invoking the handler: a concurrency key or rate limit bounced it, or
    /// the worker handed back an unrun claim (spent lease runway, unsupported definition, or attempt setup error).
    /// </summary>
    Bounced = 9,
}

/// <summary>
/// What one test-driven recovery pass for a namespace changed.
/// </summary>
public sealed record ActaRecoveryReport(int DeadWorkersMarked, int ReclaimedJobs, int ReleasedChildWaits);

/// <summary>What one test-driven admission pass for a namespace admitted: permanent-job firings and per-occurrence roots together.</summary>
public sealed record ActaAdmissionReport(int Admitted);
