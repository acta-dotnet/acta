namespace Acta;

/// <summary>
/// One row in <c>acta.jobs</c>, Acta's only work unit: the append-mostly identity/input record.
/// Hot mutable state (status, next run, counters, retention, the one stored result) lives on the 1:1
/// <c>jobs_state</c> row, which also carries execution ownership/TTL (<c>locks</c> holds named locks only).
/// A scheduled definition's permanent job is one reusable row that sits Idle between firings; its schedules' cursors live
/// on <c>schedules_state</c>, so a firing adds no job row (a per-occurrence definition's root is the exception).
/// </summary>
[DbTable("jobs", DisableLockEscalation = true, DisablePageLocks = true)]
[DbPrimaryKey(Name = "pk_jobs", Columns = ["job_id"])]
// A job ref is a random GUID, so its inserts land all over ux_jobs_ref (docs/sql-internals.md, "Job and event ids").
[DbUniqueIndex(Name = "ux_jobs_ref", Columns = ["job_ref"], SqlServerFillFactor = 80, Usage = "uniqueness")]
[DbUniqueIndex(
    Name = "ux_jobs_idempotency_key_root",
    Columns = ["namespace_id", "idempotency_key"],
    Filter = "idempotency_key IS NOT NULL AND parent_job_id IS NULL",
    Usage = "uniqueness"
)]
[DbUniqueIndex(
    Name = "ux_jobs_idempotency_key_child",
    Columns = ["parent_job_id", "idempotency_key"],
    Filter = "idempotency_key IS NOT NULL AND parent_job_id IS NOT NULL",
    Usage = "uniqueness"
)]
// One permanent slot per scheduled definition: registration inserts through it and finds the slot by it.
[DbUniqueIndex(Name = "ux_jobs_slot", Columns = ["definition_id"], Filter = "job_kind_code = 20", Usage = "uniqueness")]
[DbIndex(Name = "ix_jobs_parent", Columns = ["parent_job_id"], Filter = "parent_job_id IS NOT NULL", Usage = "child_fanout")]
// The lists read these two newest first, backwards: the keys rise with the clock, so an enqueue appends at the end of
// an ascending index, where a descending one would take every insert on its first page.
[DbIndex(Name = "ix_jobs_namespace_created", Columns = ["namespace_id", "created_at_utc", "job_id"], Usage = "dashboard_grid")]
[DbIndex(
    Name = "ix_jobs_correlation_key",
    Columns = ["correlation_key", "created_at_utc", "job_id"],
    Filter = "correlation_key IS NOT NULL",
    Usage = "read_api"
)]
[DbCheck(Name = "ck_jobs_input_pair", Sql = "(input_format_id = 0 AND input IS NULL) OR (input_format_id <> 0 AND input IS NOT NULL)")]
// A child names its parent and its tree's root; a root names neither.
[DbCheck(
    Name = "ck_jobs_lineage_pair",
    Sql = "(parent_job_id IS NULL AND lineage_root_job_id IS NULL) OR (parent_job_id IS NOT NULL AND lineage_root_job_id IS NOT NULL)"
)]
[DbCheck(
    Name = "ck_jobs_occurrence_schedule",
    Sql = "(job_kind_code = 30 AND schedule_id IS NOT NULL) OR (job_kind_code <> 30 AND schedule_id IS NULL)"
)]
internal sealed class JobEntity : IEntity<long>
{
    // ---------- Identity ----------

    /// <summary>
    /// Primary key and internal engine identity, used by every join, claim, event, and lock; the public handle is
    /// <see cref="JobRef"/>. The database assigns the id at INSERT, in ranges on SQL Server
    /// (docs/sql-internals.md, "Job and event ids"), and <c>enqueue_jobs</c> correlates the <c>RETURNING</c>/<c>OUTPUT</c> rows
    /// back to their input via the caller-supplied <see cref="JobRef"/> (insertion order is not guaranteed). The id is
    /// unique, not dense, and not in write order across sessions.
    /// </summary>
    [DbColumn("job_id", DbKind.Int64, IdentityCache = 100, IdentityRanged = true)]
    public long Id { get; init; }

    /// <summary>
    /// The public reference clients see in place of the numeric id ("job_" plus the Guid's 32 hex digits),
    /// minted in C# as a UUIDv7 (<see cref="Acta.JobRef.New"/>); the enqueue routines default a missing one, which
    /// no C# path relies on. It is copied onto alerts, and it is never used for joins, claim order, or keyset paging.
    /// </summary>
    [DbColumn("job_ref", DbKind.Guid)]
    public Guid JobRef { get; init; }

    /// <summary>
    /// Ordinary, the permanent job of a scheduled definition (<c>ux_jobs_slot</c> allows one per definition), or the
    /// root a schedule admitted for one occurrence (<c>ck_jobs_occurrence_schedule</c> ties it to <c>schedule_id</c>).
    /// Written at insert, never mutated: what the row is does not depend on the schedules it owns or on its key.
    /// </summary>
    [DbColumn("job_kind_code")]
    public JobKind Kind { get; init; }

    // ---------- Scope / routing ----------

    /// <summary>
    /// Service-owned execution boundary and the hot-path claim filter. FK semantics enforced by SP, not DB.
    /// </summary>
    [DbColumn("namespace_id", DbKind.Int32)]
    public int NamespaceId { get; init; }

    /// <summary>
    /// Surrogate key into <c>definitions</c>; keeps the hot row narrow.
    /// </summary>
    [DbColumn("definition_id", DbKind.Int32)]
    public int DefinitionId { get; init; }

    /// <summary>
    /// Identifies the lineage tree this Job belongs to. <c>NULL</c> for root jobs (the root is its own
    /// <see cref="Id"/>); children carry <c>parent.LineageRootJobId</c>. Set at INSERT, never mutated.
    /// </summary>
    [DbColumn("lineage_root_job_id", DbKind.Int64)]
    public long? LineageRootJobId { get; init; }

    /// <summary>
    /// Causal parent for child jobs; null for root jobs. No FK; SP write-time validation.
    /// </summary>
    [DbColumn("parent_job_id", DbKind.Int64)]
    public long? ParentJobId { get; init; }

    /// <summary>
    /// Optional customer / business entity this Job is <em>about</em>, resolved from the enqueue
    /// <c>TenantName</c> against the <c>tenants</c> catalog. NULL when the enqueue supplied no tenant
    /// (and for system Jobs). Immutable after enqueue; child Jobs inherit the parent's tenant unless
    /// they supply their own. Audit / query / runtime scope only, never a claim or scheduling scope.
    /// </summary>
    [DbColumn("tenant_id", DbKind.Int32)]
    public int? TenantId { get; init; }

    /// <summary>
    /// The schedule that admitted this root: provenance, never ownership, so no foreign key ties the two. NULL on
    /// every kind but occurrence (<c>ck_jobs_occurrence_schedule</c>). Set at INSERT, never mutated.
    /// </summary>
    [DbColumn("schedule_id", DbKind.Int32)]
    public int? ScheduleId { get; init; }

    // ---------- Caller keys ----------

    /// <summary>
    /// Idempotency key on enqueue and a stable address for <c>IJobs.GetIdAsync</c>, compared exactly; user keys
    /// cannot start with <c>"sys."</c> in any case. Root jobs are unique per namespace (<c>ux_jobs_idempotency_key_root</c>) and children per direct
    /// parent (<c>ux_jobs_idempotency_key_child</c>). A permanent job carries no key, so an
    /// ordinary job keyed by the job's name is unrelated to it; a per-occurrence root carries
    /// <c>sys.occurrence.{hash}.{instant}</c>, and a manually triggered one <c>sys.manual.{firing}</c>.
    /// </summary>
    [DbColumn("idempotency_key", DbKind.UnicodeString, Size = 128, CaseExact = true)]
    public string? IdempotencyKey { get; init; }

    /// <summary>
    /// Correlation key threading related jobs across systems, a case-sensitive key like the idempotency key: the
    /// caller's own value, or the W3C traceparent of the job's enqueue span, which a traced application that gives
    /// no key stores. A child given none inherits its parent's. At most 128 chars; null = uncorrelated.
    /// </summary>
    [DbColumn("correlation_key", DbKind.UnicodeString, Size = 128, CaseExact = true)]
    public string? CorrelationKey { get; init; }

    /// <summary>
    /// Named concurrency key, a case-sensitive key like the idempotency key. Enforced by execution-time lock slot leases
    /// (concurrency rows of <c>locks</c> named for the key) the runner takes after claim; a claimed loser re-arms
    /// Ready after the fixed bounce delay. The key alone admits one at a time; the definition's
    /// <c>concurrency_limit</c> widens it to that many lock slots.
    /// </summary>
    [DbColumn("concurrency_key", DbKind.UnicodeString, Size = 128, CaseExact = true)]
    public string? ConcurrencyKey { get; init; }

    // ---------- Input ----------

    /// <summary>
    /// Format-id selector for this row's input. <c>0</c> means no input (<c>JobPayloadFormat.None</c>);
    /// the <c>ck_jobs_input_pair</c> CHECK enforces that <c>input_format_id = 0</c> holds exactly when
    /// <c>input IS NULL</c>.
    /// </summary>
    [DbColumn("input_format_id", DbKind.Byte)]
    public byte InputFormatId { get; init; }

    /// <summary>
    /// Encoded input payload. NULL when <see cref="InputFormatId"/> is <c>0</c> (no input);
    /// non-NULL otherwise (may be an empty byte sequence for a legitimately empty
    /// <c>bytes</c> payload). Format governed by <see cref="InputFormatId"/>.
    /// </summary>
    [DbColumn("input", DbKind.BinaryPayload)]
    public byte[]? Input { get; init; }

    // ---------- Event recording ----------

    /// <summary>
    /// Per-job snapshot of the definition's event recording policy, copied from <c>definitions</c> at
    /// enqueue, so a statement that writes per-job <c>events</c> reads the policy without a join: <c>Audit</c>
    /// writes all, and <c>Failures</c> what the <c>failures</c> code of the event-recording family lists. A system
    /// or catalog event is written whatever this column says.
    /// </summary>
    [DbColumn("event_recording_code")]
    public EventRecording EventRecording { get; init; }

    // ---------- Audit ----------

    /// <summary>
    /// When the Job was enqueued. Set server-side.
    /// </summary>
    [DbColumn("created_at_utc", DbKind.UtcInstant, Default = DbDefault.UtcNow)]
    public DateTime CreatedAtUtc { get; set; }
}
