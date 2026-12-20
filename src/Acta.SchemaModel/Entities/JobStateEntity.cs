namespace Acta;

/// <summary>
/// The hot, mutable state of one job, one row per <c>jobs</c> row, split out so claim and complete churn never
/// rewrites the identity and input row. Every state transition updates it and bumps <see cref="Version"/>, the CAS
/// token; the lease (<see cref="LeasedByWorkerId"/>, <see cref="LeaseExpiresAtUtc"/>) lives here too, so a claim is
/// one update and a heartbeat extends the lease without bumping the version. The creation instant is on the jobs row.
/// </summary>
[DbTable("jobs_state", DisableLockEscalation = true, DisablePageLocks = true, AggressiveAutovacuum = true)]
[DbPrimaryKey(Name = "pk_jobs_state", Columns = ["job_id"], Manual = true)]
[DbForeignKey(
    Name = "fk_jobs_state_jobs",
    Target = typeof(JobEntity),
    TargetColumn = "job_id",
    Column = "job_id",
    OnDelete = DbForeignKeyAction.NoAction
)]
[DbForeignKey(
    Name = "fk_jobs_state_lanes",
    Target = typeof(LaneEntity),
    TargetColumn = "lane_id",
    Column = "lane_id",
    OnDelete = DbForeignKeyAction.NoAction
)]
// Holds exactly the rows that can come due by time: Ready rows, and Suspended rows carrying a durable
// wait's expiration in next_run_at_utc. A Suspended row with a NULL next_run_at_utc is an unbounded wait
// that only a signal or a child settle can wake, and it stays out of the index, because SQL Server and
// SQLite sort NULLs first and every claim would otherwise read past every parked wait in its band. A SQL
// Server filtered index accepts AND-ed simple predicates only, and every query that must use the index
// restates the whole filter as top-level AND terms. The claim seeks one priority band at a time on
// (namespace_id, job_priority_code, next_run_at_utc) and stops at the band's first row past the current instant.
// job_status_code trails the seek and sort keys purely to keep the claim covering: the claim reports the
// status each row leaves, and without the column every candidate row costs a heap lookup on the hottest
// query in the system.
[DbIndex(
    Name = "ix_jobs_state_claim_ready",
    Columns = ["namespace_id", "job_priority_code", "next_run_at_utc", "job_id", "job_status_code"],
    Descending = ["job_priority_code"],
    Filter = "job_status_code IN (10, 20) AND next_run_at_utc IS NOT NULL",
    Usage = "claim_hot_path"
)]
// A namespace's finished jobs in the order they expire: PurgeExpiredJobs seeks the expired ones from the old end. A row
// enters when a job lands Succeeded, Failed, or Cancelled, which stamps the date, and leaves when a restart clears it
// or the job is deleted. A landing stamps the date from the clock, so the jobs a namespace keeps for one length all
// insert at one end of the key (docs/sql-internals.md, "Job and event ids").
[DbIndex(
    Name = "ix_jobs_state_retention",
    Columns = ["namespace_id", "retention_until_utc", "job_id"],
    Filter = "retention_until_utc IS NOT NULL",
    Usage = "maintenance"
)]
// job_status_code stays in the filter but out of the key, which is all the heartbeat needs.
[DbIndex(
    Name = "ix_jobs_state_worker_inflight",
    Columns = ["leased_by_worker_id", "job_id"],
    Filter = "leased_by_worker_id IS NOT NULL AND job_status_code = 50",
    Usage = "heartbeat"
)]
// A lane's unfinished members, in position order: enqueue asks whether the lane has one, and a settle
// finds the first one to promote. The filter lists the unfinished statuses positively,
// because a SQL Server filtered index accepts IN but not NOT IN, and every query that must use the
// index restates it.
[DbIndex(
    Name = "ix_jobs_state_lane",
    Columns = ["lane_id", "lane_position"],
    Filter = "lane_id IS NOT NULL AND job_status_code IN (10, 15, 20, 30, 50)",
    Usage = "lane"
)]
// A namespace's failed jobs: the overview's count and its Failed list read only failed rows, never the namespace's
// history. A row enters only when a job fails terminally, so the success path never writes it.
[DbIndex(Name = "ix_jobs_state_failed", Columns = ["namespace_id", "job_id"], Filter = "job_status_code = 200", Usage = "dashboard")]
// Every member of a lane, finished or not, each at a position of its own: an enqueue takes the position from the
// lane's counter under the lane's row lock, and the index refuses a second member at one. Retention asks through it
// whether any jobs_state row still references a lane before deleting it, and the fk_jobs_state_lanes check on that
// delete seeks it too. Neither column changes, so only a laned insert or purge writes it.
[DbUniqueIndex(
    Name = "ux_jobs_state_lane_position",
    Columns = ["lane_id", "lane_position"],
    Filter = "lane_id IS NOT NULL",
    Usage = "uniqueness"
)]
// Only a laned Job can wait behind its lane.
[DbCheck(Name = "ck_jobs_state_blocked_lane", Sql = "job_status_code <> 15 OR lane_id IS NOT NULL")]
[DbCheck(
    Name = "ck_jobs_state_lane_position_pair",
    Sql = "(lane_id IS NULL AND lane_position IS NULL) OR (lane_id IS NOT NULL AND lane_position IS NOT NULL)"
)]
[DbCheck(
    Name = "ck_jobs_state_lease_consistency",
    Sql = "(leased_by_worker_id IS NULL AND lease_expires_at_utc IS NULL) OR (leased_by_worker_id IS NOT NULL AND lease_expires_at_utc IS NOT NULL)"
)]
[DbCheck(Name = "ck_jobs_state_counters", Sql = "execution_number >= 0 AND failure_count >= 0")]
// The one code column held to its values. The claim seeks the bands by name, so a priority between two of them
// would be stored and never claimed; a new band changes this check in the migration that teaches the claim.
[DbCheck(Name = "ck_jobs_state_priority_band", Sql = "job_priority_code IN (10, 50, 70, 90, 100)")]
// Both directions, so with ck_jobs_state_lease_consistency Executing and a complete lease pair are the same
// fact. ClaimJob and ClaimJobs are the only routines that enter Executing, and each writes the lease in the
// same statement. Every routine that nulls the lease leaves Executing in the same statement: CompleteExecutions,
// ReclaimStuckJobs, CancelJob, RestartJob.
[DbCheck(Name = "ck_jobs_state_status_lease", Sql = "job_status_code = 50 OR leased_by_worker_id IS NULL")]
[DbCheck(Name = "ck_jobs_state_inflight_leased", Sql = "job_status_code <> 50 OR leased_by_worker_id IS NOT NULL")]
// A Ready row is due at a known instant, which is what lets ix_jobs_state_claim_ready leave out NULL instants
// without losing a Ready row, and lets the claim seek it in its own order instead of sorting. Every routine that lands Ready writes the instant
// in the same statement or the one before it: EnqueueJob, EnqueueJobs, RegisterSchedules, RestartJob, ResumeJob,
// RescheduleJob, TriggerSchedule, RaiseJobSignal, CompleteExecutions (re-arm and signal release),
// ReclaimStuckJobs. NULL is reserved for a Suspended row's unbounded wait.
[DbCheck(Name = "ck_jobs_state_ready_due", Sql = "job_status_code <> 10 OR next_run_at_utc IS NOT NULL")]
// A Blocked row keeps the instant it comes due at, which its promotion to Ready carries on. Every routine that lands
// Blocked writes the instant in the same statement: EnqueueJob, EnqueueJobs, RescheduleJob, RestartJob, ResumeJob.
[DbCheck(Name = "ck_jobs_state_blocked_due", Sql = "job_status_code <> 15 OR next_run_at_utc IS NOT NULL")]
// An Idle permanent slot has nothing admitted, so nothing to come due: admission is what gives it a claim time.
[DbCheck(Name = "ck_jobs_state_idle", Sql = "job_status_code <> 40 OR next_run_at_utc IS NULL")]
[DbCheck(
    Name = "ck_jobs_state_result_pair",
    Sql = "(result_format_id = 0 AND result IS NULL) OR (result_format_id <> 0 AND result IS NOT NULL)"
)]
// No result while Executing: every claim clears it in the statement that enters Executing, so a stored result always
// belongs to the row's execution_number.
[DbCheck(Name = "ck_jobs_state_result_idle", Sql = "result_format_id = 0 OR job_status_code <> 50")]
internal sealed class JobStateEntity : IEntity<long>
{
    /// <summary>
    /// Owning Job; primary key, 1:1 with <c>jobs</c> and written in the same enqueue transaction. Retention deletes
    /// this row before the job's. Supplied by enqueue, never DB-assigned.
    /// </summary>
    [DbColumn("job_id", DbKind.Int64)]
    public long Id { get; init; }

    /// <summary>
    /// Immutable copy of the owning Job's namespace, denormalized so the hot claim and the reclaim
    /// filter and seek without joining <c>jobs</c> (<c>ix_jobs_state_claim_ready</c> leads with it).
    /// Written once at insert, never updated.
    /// </summary>
    [DbColumn("namespace_id", DbKind.Int32)]
    public int NamespaceId { get; init; }

    /// <summary>
    /// The owning Job's lane, NULL for an unlaned Job. Written once at insert, never updated.
    /// A laned Job enters Ready only while no older member of its lane is unfinished; otherwise it
    /// enters <c>Blocked</c> and the settle of the member ahead of it promotes it.
    /// </summary>
    [DbColumn("lane_id", DbKind.Int64)]
    public long? LaneId { get; init; }

    /// <summary>
    /// The Job's place in its lane, taken from <c>lanes.last_position</c> under the lane lock at enqueue, NULL for an
    /// unlaned Job. A lane runs its members in position order, and an older member is one with a lower position.
    /// Written once at insert, never updated, so a restarted Job keeps its place.
    /// </summary>
    [DbColumn("lane_position", DbKind.Int64)]
    public long? LanePosition { get; init; }

    /// <summary>
    /// Durable lifecycle of the Job (Ready / Blocked / Suspended / Paused / Idle / Executing / Succeeded / Failed /
    /// Cancelled); only a permanent job is ever Idle, between firings.
    /// </summary>
    [DbColumn("job_status_code")]
    public JobStatus Status { get; set; }

    /// <summary>
    /// Claim-order key set from the definition policy, definition override, or per-enqueue override.
    /// </summary>
    [DbColumn("job_priority_code")]
    public JobPriority Priority { get; set; }

    /// <summary>
    /// Next claim instant; the hot-path claim filter compares against this. A <c>Ready</c> row always
    /// carries it, enforced by <c>ck_jobs_state_ready_due</c>. On a <c>Suspended</c> row it carries the
    /// awaited checkpoint's expiration, or NULL for an unbounded wait, which is what keeps an unbounded wait
    /// unclaimable while a bounded one wakes at its deadline.
    /// </summary>
    [DbColumn("next_run_at_utc", DbKind.UtcInstant)]
    public DateTime? NextRunAtUtc { get; set; }

    /// <summary>
    /// Monotonic-lifetime claim counter; incremented atomically on each claim. It follows claims, not
    /// scheduled occurrences, so retries and reclaims advance it too. Int64: no job row lives long enough to exhaust it.
    /// </summary>
    [DbColumn("execution_number", DbKind.Int64)]
    public long ExecutionNumber { get; set; }

    /// <summary>
    /// Failure counter for the current cycle, compared against <c>MaxAttempts</c>. A permanent job counts its
    /// current firing: admission zeroes it, and a spent budget returns the job to Idle instead of failing it.
    /// </summary>
    [DbColumn("failure_count", DbKind.Int32)]
    public int FailureCount { get; set; }

    /// <summary>
    /// Worker that currently holds the in-flight execution lease, if any. No FK; write-time
    /// validation in the claim routine. Paired with <see cref="LeaseExpiresAtUtc"/> by
    /// <c>ck_jobs_state_lease_consistency</c>, and bound to <see cref="Status"/> in both directions by
    /// <c>ck_jobs_state_status_lease</c> and <c>ck_jobs_state_inflight_leased</c>: set exactly while the
    /// status is <c>Executing</c>, NULL otherwise.
    /// </summary>
    [DbColumn("leased_by_worker_id", DbKind.Int32)]
    public int? LeasedByWorkerId { get; set; }

    /// <summary>
    /// Execution lease expiry instant; the heartbeat pushes it forward without bumping
    /// <see cref="Version"/>, and crash recovery reclaims in-flight rows past it.
    /// </summary>
    [DbColumn("lease_expires_at_utc", DbKind.UtcInstant)]
    public DateTime? LeaseExpiresAtUtc { get; set; }

    /// <summary>
    /// When <c>sys.retention</c> deletes the owning job and this row.
    /// </summary>
    [DbColumn("retention_until_utc", DbKind.UtcInstant, SqlServerWholeSeconds = true)]
    public DateTime? RetentionUntilUtc { get; set; }

    /// <summary>When the row was last updated. Set server-side on every mutation.</summary>
    [DbColumn("modified_at_utc", DbKind.UtcInstant, Default = DbDefault.UtcNow)]
    public DateTime ModifiedAtUtc { get; set; }

    /// <summary>
    /// Format-id selector for <see cref="Result"/>; <c>0</c> means no result. A success stores the job's result, a
    /// permanent job's successful occurrence overwriting the last one, and every claim and restart clears it.
    /// </summary>
    [DbColumn("result_format_id", DbKind.Byte, Default = DbDefault.Zero)]
    public byte ResultFormatId { get; set; }

    /// <summary>Encoded result payload; opaque bytes governed by <see cref="ResultFormatId"/>.</summary>
    [DbColumn("result", DbKind.BinaryPayload)]
    public byte[]? Result { get; set; }

    /// <summary>
    /// Optimistic-concurrency token for state transitions, bumped by every update except the heartbeat and a replayed
    /// start. Int64 like the public <c>expectedVersion</c>: no job row lives long enough to exhaust it.
    /// </summary>
    [DbColumn("version", DbKind.Int64, Default = DbDefault.Zero)]
    [DbConcurrencyToken]
    public long Version { get; set; }
}
