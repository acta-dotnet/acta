namespace Acta;

/// <summary>
/// Tunable settings for an Acta deployment, bound via <c>IOptions&lt;JobsOptions&gt;</c>; per-definition policy
/// (retry, backoff, retention, alert profile) lives on the <c>definitions</c> row and <c>[Job(...)]</c>.
/// Engine-level coordination and tuning settings live under <see cref="Advanced"/>. Per-process settings may differ;
/// <see cref="DeploymentVersion"/> must differ across a rolling deploy.
/// </summary>
public sealed class JobsOptions
{
    /// <summary>
    /// Acta keeps finished work and its history for 90 days; change it in one place, and a job that should go sooner or
    /// stay longer says so. This is the retention of every job whose <c>[Job]</c> states no <c>Retention</c>, written to
    /// its definition at the next deploy, and how long Acta keeps every <c>events</c> row, audit timeline and execution
    /// events alike; every <c>alerts</c> row whatever its state, so a still-failing job whose open incident ages out opens a
    /// fresh one on its next failure; and every terminal <c>workers</c> row, counted from its last heartbeat and its last
    /// event, and never while a job it leased is still Executing. A whole number of hours, from 1 hour to 24,855 days.
    /// </summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(90);

    /// <summary>
    /// The most handlers one worker runs at once, from 1 to 1024. Each <c>AddWorker(...)</c> in a process is its own
    /// worker with this many executors. Default <c>clamp(ProcessorCount * 16, 32, 256)</c>. When the handlers await HTTP
    /// requests or other outside calls, or for a fixed count, set this and <see cref="MinConcurrentExecutors"/> to the
    /// same number; otherwise leave both unset. Above the minimum, raising this one alone raises only the ceiling: a
    /// worker starts at the minimum and adds executors only when it claims, which it does while an executor is free.
    /// </summary>
    public int MaxConcurrentExecutors { get; set; } = Math.Clamp(Environment.ProcessorCount * 16, 32, 256);

    /// <summary>
    /// The executors one worker starts with, and returns to when it runs out of work, from 1 to 1024; full claims scale
    /// the count toward <see cref="MaxConcurrentExecutors"/>. Default <c>clamp(ProcessorCount * 4, 8, 64)</c>, capped at
    /// <see cref="MaxConcurrentExecutors"/> when higher. When the handlers await HTTP requests or other outside calls,
    /// set both to the same number: executors that all wait leave none free to claim, so the worker stays at this count
    /// while jobs wait.
    /// </summary>
    public int MinConcurrentExecutors { get; set; } = Math.Clamp(Environment.ProcessorCount * 4, 8, 64);

    internal int EffectiveMinConcurrentExecutors => Math.Min(MinConcurrentExecutors, MaxConcurrentExecutors);

    /// <summary>
    /// How long a worker below <see cref="MaxConcurrentExecutors"/> waits for a free executor before it says so in the
    /// log, or two handler runs when that is longer.
    /// </summary>
    internal TimeSpan ExecutorsBusyNotice { get; set; } = TimeSpan.FromSeconds(10);

    private string? _environmentName = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
        ?? Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
        ?? "Production";

    internal bool HasExplicitEnvironmentName { get; private set; }

    /// <summary>
    /// Per-process deployment environment name this worker runs as, matched case-insensitively against a
    /// <c>[Schedule]</c>'s <c>Environments</c> list to decide whether that schedule registers here. Binds from DI
    /// <c>IHostEnvironment.EnvironmentName</c> when left unset, falling back to <c>DOTNET_ENVIRONMENT</c>,
    /// <c>ASPNETCORE_ENVIRONMENT</c>, or <c>"Production"</c>. Null or empty registers only wildcard schedules.
    /// </summary>
    public string? EnvironmentName
    {
        get => _environmentName;
        set
        {
            _environmentName = value;
            HasExplicitEnvironmentName = true;
        }
    }

    internal void ApplyDefaultEnvironmentName(string? environmentName)
    {
        if (!HasExplicitEnvironmentName && !string.IsNullOrWhiteSpace(environmentName))
        {
            _environmentName = environmentName;
        }
    }

    /// <summary>
    /// Per-process; must differ across a rolling deploy (it identifies the build). Opaque deployment
    /// version (git SHA, build tag) written to <c>workers.deployment_version</c>. When <c>null</c>,
    /// the runtime derives it from the entry assembly's informational version. Either way it is 1 to 128 printable ASCII
    /// characters with no space at either end, or the app refuses to deploy and to start a worker.
    /// </summary>
    public string? DeploymentVersion { get; set; }

    /// <summary>
    /// What a deploy does when it changes a definition's contract columns (input or result type, payload format),
    /// removes a durable name its handler recorded (a step, signal, timer, variable, or child name; a rename removes the
    /// old one), or takes the at-most-once guard from a step. <c>Warn</c> (default) deploys and logs a warning;
    /// <c>Fail</c> refuses the deploy, writing nothing, unless it runs with <c>--force</c>. A payload change never
    /// corrupts already-enqueued rows, which decode by their own stored format id; a removed name repeats or loses the
    /// work a job in flight recorded under it, and a step without its guard can run again.
    /// </summary>
    public ContractDriftMode ContractDriftMode { get; set; } = ContractDriftMode.Warn;

    /// <summary>
    /// Failures within one incident at which an automatic failure alert escalates to <c>ThresholdReached</c>
    /// (<c>Error</c> severity). The <c>sys.alerts</c> generate phase reads the post-upsert <c>occurrence_count</c>
    /// from <c>RaiseAlert</c>, with no JOIN to the mutable <c>jobs_state.failure_count</c>, and escalates when it meets
    /// this value and the row's high-water mark names the event being projected, so a crash-replay re-fires only for
    /// the event that crossed. The count starts at 1 when the incident opens and only climbs until a success resolves
    /// it, so the escalation fires once per incident and reads as "N failures since this broke". Default 3.
    /// </summary>
    public int AlertFailureThreshold { get; set; } = 3;

    /// <summary>
    /// How often an alert that is still unresolved re-notifies its channel. An incident notifies once when it opens;
    /// while it stays open, repeats collapse onto its row without re-sending, and once delivery has settled the row
    /// becomes deliverable again after this span: one reminder per incident per interval, so a job broken all week
    /// pages daily rather than on every failure. A delivered manual alert is notified once and its caller owns
    /// resolving it; only a manual alert whose send failed re-attempts on this cadence. A delivery policy, never a
    /// deduplication rule: it affects neither which <c>alerts</c> rows exist nor their counts. Default 24 hours.
    /// </summary>
    public TimeSpan AlertReminderInterval { get; set; } = TimeSpan.FromHours(24);

    /// <summary>
    /// Startup check that every alerting definition routes to a configured alert channel in its worker
    /// namespace (its declared <c>AlertChannelName</c>, else the implicit <c>"default"</c>). <c>Off</c>
    /// skips it, <c>Warn</c> (default) logs each unroutable definition, <c>Fail</c> throws at worker
    /// initialization.
    /// </summary>
    public AlertChannelValidationMode AlertChannelValidationMode { get; set; } = AlertChannelValidationMode.Warn;

    /// <summary>
    /// Advanced engine coordination, polling, payload-limit, and safety-override settings.
    /// </summary>
    public JobsAdvancedOptions Advanced { get; } = new();

    /// <summary>
    /// Lower clamp on the idle claim-loop sleep, so an empty claim whose horizon says work is already
    /// due (a due row transiently locked by another worker) retries after this floor instead of
    /// spinning. Fixed at 50ms: engine tuning with no operator-legible meaning.
    /// </summary>
    internal TimeSpan MinPollFloor { get; set; } = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Maximum random jitter added to the idle claim-loop sleep so workers holding the same deadline
    /// wake staggered instead of stampeding the claim index. A signaled wakeup returns unjittered, the
    /// sleep never extends past <see cref="JobsAdvancedOptions.SafetyPollInterval"/>, and a deadline-woken job may be
    /// claimed up to this much after its due instant. Fixed at 100ms.
    /// </summary>
    internal TimeSpan ClaimIdleJitterMax { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// The largest share of <see cref="JobsAdvancedOptions.SafetyPollInterval"/> the claim loop takes off a sleep with
    /// nothing due before the interval ends.
    /// </summary>
    internal const double SafetyPollJitter = 0.2;

    /// <summary>
    /// Fixed re-arm delay in seconds for a claimed concurrency-key job that finds its key lock held at
    /// execution admission. The loser returns to Ready with <c>next_run_at_utc</c> pushed this far
    /// forward (budget-neutral), so the delay is the contention throttle (no backoff, no counter).
    /// Fixed at 2s.
    /// </summary>
    internal int ConcurrencyKeyBounceDelaySeconds { get; set; } = 2;

    /// <summary>
    /// The most parked jobs one pass of a definition retire cancels, each pass its own transaction, so what a pass
    /// locks, writes and carries stays this small whatever the definition holds. Fixed at 1,000.
    /// </summary>
    internal int RetirePassSize { get; set; } = 1000;

    /// <summary>
    /// How many failed delivery attempts the <c>sys.alerts</c> deliver phase makes before a <c>alerts</c>
    /// is marked terminal <c>Failed</c>. Each retryable failure bumps <c>retry_count</c> and defers the
    /// next attempt by a backoff curve; once <c>retry_count</c> reaches this cap the row stops retrying.
    /// Fixed at 5.
    /// </summary>
    internal int AlertDeliveryMaxRetries { get; set; } = 5;

    /// <summary>
    /// The largest result a handler or a step stores under a given cap: 16 MiB, or the cap where a host set it higher. A
    /// result comes from a body that has already run, so the cap only warns about it; past this ceiling the job or the step
    /// fails for good.
    /// </summary>
    internal static int ResultCeilingBytes(int maxInlinePayloadBytes) => Math.Max(maxInlinePayloadBytes, 16 * 1024 * 1024);
}

/// <summary>
/// Advanced engine coordination, polling, payload-limit, and safety-override settings on <see cref="JobsOptions"/>.
/// Most deployments leave these at their defaults; the coordination triple (<see cref="HeartbeatInterval"/>,
/// <see cref="LeaseTtl"/>, <see cref="WorkerDeadAfter"/>) must agree across every worker sharing a database.
/// </summary>
public sealed class JobsAdvancedOptions
{
    /// <summary>
    /// Coordination invariant, and the only one you set: cadence of the background loop that refreshes every in-flight
    /// lease this process holds and stamps <c>workers.last_seen_at_utc</c>, on its own timer, so long-running handlers
    /// cannot starve it. <see cref="LeaseTtl"/> and <see cref="WorkerDeadAfter"/> derive from it, since all three must
    /// agree across every worker. Leave the default of 45s unless a dead worker's jobs must come back sooner than a few
    /// minutes: a shorter one writes that much more often, and a worker cancels its running attempts when the database
    /// has not answered it for about two and a half beats. At least 250 ms and at most 6 hours.
    /// </summary>
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>
    /// Derived, <see cref="HeartbeatInterval"/> x4: worker-wide lease window, set on every claim and refreshed by the
    /// heartbeat while a handler executes. The multiple keeps a live worker's own jobs from being reclaimed mid-run: it
    /// can miss three beats before crash recovery may take its leases. Long-running handlers stay alive through
    /// heartbeating, not a longer lease, and there is no per-definition override, which would re-add a JOIN to
    /// <c>definitions</c> on the hot claim path. Default 180s.
    /// </summary>
    public TimeSpan LeaseTtl => TimeSpan.FromSeconds(LeaseTtlSeconds);

    /// <summary><see cref="LeaseTtl"/> in whole seconds, as the routines take it; tests set it directly.</summary>
    internal int LeaseTtlSeconds
    {
        get => _leaseTtlSeconds ?? (int)(HeartbeatInterval.TotalSeconds * LeaseHeartbeatMultiple);
        set => _leaseTtlSeconds = value;
    }

    /// <summary>
    /// Derived, <see cref="HeartbeatInterval"/> x7, the lease window plus three further beats: how long a worker may
    /// go without heartbeating before crash recovery flips its <c>workers</c> row from Active to Dead. The margin past
    /// the lease keeps a worker whose leases just lapsed from being retired while it might still recover. Recovery
    /// counts from the silent worker's own <c>expires_at_utc</c> and adds the margin of the worker running the pass,
    /// the second reason this is derived. The retention sweep deletes Dead rows per <see cref="JobsOptions.Retention"/>.
    /// Default 315s.
    /// </summary>
    public TimeSpan WorkerDeadAfter
    {
        get => _workerDeadAfter ?? HeartbeatInterval * DeadAfterHeartbeatMultiple;
        internal set => _workerDeadAfter = value;
    }

    /// <summary>
    /// Per-process upper bound on how long an idle claim loop sleeps between polls: the floor that bounds discovery of
    /// work made Ready by a process this one shares no wake with, of a job enqueued inside a caller's own transaction,
    /// and of any lost wake. Leave the default of 1s: an ordinary enqueue in the same process wakes the worker, a job
    /// that comes due is claimed a fraction of a second after its instant whatever this is, and under 1s (at least
    /// 100ms) every idle worker polls that much more often; a longer one trades latency for fewer idle round-trips.
    /// With nothing due sooner, an idle worker sleeps between four fifths of it and the whole of it.
    /// </summary>
    public TimeSpan SafetyPollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Lower clamp on <see cref="FailedPollBackoff"/>, so a database that is down is not asked, and its error not
    /// logged, many times a second. Fixed at 1s: engine tuning with no operator-legible meaning.
    /// </summary>
    internal TimeSpan MinFailedPollBackoff { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The pause after a claim or an admission pass failed: the safety poll, clamped from below.</summary>
    internal TimeSpan FailedPollBackoff => SafetyPollInterval < MinFailedPollBackoff ? MinFailedPollBackoff : SafetyPollInterval;

    /// <summary>
    /// How long a claim handed back for want of a handler stays not due: the safety poll in whole seconds, the store's
    /// unit, rounded up so that an interval under a second is not a delay of zero.
    /// </summary>
    internal TimeSpan HandBackDelay => TimeSpan.FromSeconds(Math.Ceiling(SafetyPollInterval.TotalSeconds));

    /// <summary>
    /// When <c>true</c> (default), each worker namespace auto-registers <c>sys.alerts</c> and <c>sys.retention</c>
    /// with their permanent jobs (idempotent, and may differ per process), and the worker runs crash recovery.
    /// <strong>Turning it off disables crash recovery:</strong> crash recovery alone marks dead workers and reclaims
    /// their in-flight jobs, so without it a dead worker's jobs stay <c>Executing</c> forever; the runtime warns at
    /// startup, and "driven externally" means you wrote the reclaim sweep yourself. <c>sys.outbox</c> registers only
    /// with <c>AddOutboxRelay</c>, which brings crash recovery and <c>sys.alerts</c> even when this is false.
    /// </summary>
    public bool RunSystemJobs { get; set; } = true;

    /// <summary>
    /// Worker initialization measures the host-vs-database clock offset and throws when it exceeds the
    /// framework fail threshold (10s; 2s only warns), because a drifted host clock silently corrupts
    /// lease-expiry and schedule math. Set this <c>true</c> to downgrade that startup failure to a
    /// warning when the skew is understood and accepted. Default <c>false</c> (fail-loud).
    /// </summary>
    public bool AllowClockSkew { get; set; }

    /// <summary>
    /// The cap on what a caller sends, 1 MiB by default and at most 256 MB: the largest job input, variable, progress, signal
    /// value or note detail, past which the write throws <c>PayloadTooLargeException</c> and stores nothing, and the largest
    /// HTTP request body, so a body the ledger would refuse is refused at the edge with the same number. A handler's or a
    /// step's result past it is still stored, with a warning, up to 16 MiB or this cap where it is set higher. An HTTP body
    /// is a JSON envelope around its payload, so on purpose a payload of this size does not fit a request, and one sent as
    /// base64 fits up to about three quarters of it.
    /// </summary>
    public int MaxInlinePayloadBytes { get; set; } = 1024 * 1024;

    /// <summary>
    /// The lease derives at 4x the heartbeat (three missable beats of margin); the dead-worker
    /// window at 7x - three more beats before a worker is tombstoned, because retiring one that
    /// might still recover is the expensive mistake. Named constants so the relationship is
    /// greppable from either derived member.
    /// </summary>
    internal const int LeaseHeartbeatMultiple = 4;
    internal const int DeadAfterHeartbeatMultiple = 7;

    /// <summary>
    /// Null means derived, which is every deployment. The derived pair is decoupled only from
    /// inside the engine, and only by things that must vary it independently: the benchmark sweeps
    /// the lease as an experiment variable, and the drain specs need frequent beats beside a long
    /// lease so the suite's cross-test parallelism cannot starve a tick into a spurious reclaim.
    /// </summary>
    private int? _leaseTtlSeconds;
    private TimeSpan? _workerDeadAfter;
}
