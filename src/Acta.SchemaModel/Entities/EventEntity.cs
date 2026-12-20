namespace Acta;

/// <summary>
/// The append-only event history: what happened to an entity, named by <see cref="EventCode"/> and the
/// <see cref="EntityKind"/>/<see cref="EntityId"/> subject pair, with a human <see cref="EventMessage"/> and a small
/// encoded <see cref="Details"/> payload for the facts the code does not imply. Rows age out by
/// <c>JobsOptions.Retention</c> against <see cref="CreatedAtUtc"/>; no foreign key binds the subject, because
/// events outlive it, so the operations that write them keep them consistent.
/// </summary>
[DbTable("events", DisableLockEscalation = true)]
// The servers key events by (namespace_id, created_at_utc, event_id), so per-namespace timelines (ListEvents) and
// retention sweeps (PurgeExpiredEvents) seek pk_events directly without ix_events_namespace_created, and the key
// carries created_at_utc for declarative time-range partitioning. A namespace's sessions all append at one end of
// it, so SQL Server's plain completion takes turns there (docs/sql-internals.md, "Event append lock"). SQLite keeps
// event_id as its AUTOINCREMENT rowid key.
[DbPrimaryKey(Name = "pk_events", Columns = ["namespace_id", "created_at_utc", "event_id"], Identity = "event_id")]
// The events the alert projector reads: failures, and the successes past a first attempt, so the success most attempts
// end in enters no index, having no failure to resolve. SQL Server takes no OR in a filtered index
// (DbIndexAttribute.Filter), so there the set splits in two halves that ListAlertableEvents merges in cursor order.
[DbIndex(
    Name = "ix_events_alertable",
    Columns = ["namespace_id", "created_at_utc", "execution_number", "event_id"],
    Include = ["event_code"],
    Filter = "entity_code = 4 AND (event_code IN (9, 10, 13) OR (event_code = 11 AND execution_number > 1))",
    Dialects = ["pg", "sqlite"],
    Usage = "alert_raise"
)]
[DbIndex(
    Name = "ix_events_alertable_failures",
    Columns = ["namespace_id", "created_at_utc", "execution_number", "event_id"],
    Filter = "entity_code = 4 AND event_code IN (9, 10, 13)",
    Dialects = ["mssql"],
    Usage = "alert_raise"
)]
[DbIndex(
    Name = "ix_events_alertable_successes",
    Columns = ["namespace_id", "created_at_utc", "execution_number", "event_id"],
    Filter = "entity_code = 4 AND event_code = 11 AND execution_number > 1",
    Dialects = ["mssql"],
    Usage = "alert_raise"
)]
[DbIndex(Name = "ix_events_namespace_timeline", Columns = ["namespace_id", "event_code", "created_at_utc", "event_id"], Usage = "read_api")]
[DbIndex(Name = "ix_events_entity_timeline", Columns = ["entity_code", "entity_id", "created_at_utc", "event_id"], Usage = "read_api")]
[DbIndex(
    Name = "ix_events_namespace_created",
    Columns = ["namespace_id", "created_at_utc", "event_id"],
    OmitWhenPrimaryKeyLeads = true,
    Usage = "dashboard_grid"
)]
[DbIndex(
    Name = "ix_events_duration",
    Columns = ["namespace_id", "definition_id", "created_at_utc"],
    Include = ["event_code", "duration_ms", "wait_ms"],
    Filter = "event_code IN (9, 11, 13) AND duration_ms IS NOT NULL",
    Usage = "dashboard"
)]
[DbCheck(
    Name = "ck_events_details_pair",
    Sql = "(details_format_id = 0 AND details IS NULL) OR (details_format_id <> 0 AND details IS NOT NULL)"
)]
// A root job's own row stores no lineage root; its events store the job's id, so a writer that forgot the fallback fails here.
[DbCheck(Name = "ck_events_job_lineage", Sql = "entity_code <> 4 OR lineage_root_job_id IS NOT NULL")]
// The alert projector reads an attempt's event by its attempt, so a writer that left the attempt out would stop the
// projector at that row: JobExecutionFailed, JobExecutionOrphaned, JobExecutionSucceeded, JobFailed.
[DbCheck(
    Name = "ck_events_attempt_execution",
    Sql = "entity_code <> 4 OR event_code NOT IN (9, 10, 11, 13) OR execution_number IS NOT NULL"
)]
internal sealed class EventEntity : IEntity<long>
{
    /// <summary>
    /// Event row identifier, allocated independently of the history retention keeps. It promises identity only: the ids
    /// Acta allocates are unique, not dense, and not in the order events were written in across sessions. On PostgreSQL
    /// and SQL Server the key carries the namespace and the instant beside it, so no index refuses an id written by hand
    /// a second time.
    /// </summary>
    [DbColumn("event_id", DbKind.Int64, IdentityCache = 100)]
    public long Id { get; init; }

    /// <summary>
    /// Namespace this event belongs to, and the subject itself on namespace events; per-namespace timeline queries seek
    /// without joining. Tenant events belong to the sys namespace.
    /// </summary>
    [DbColumn("namespace_id", DbKind.Int32)]
    public int NamespaceId { get; init; }

    /// <summary>
    /// Worker the event names: the one that wrote an attempt's completion or a note, the stale holder of a reclaimed
    /// lease, and the subject itself on worker events, also when another worker's sweep wrote them. No FK. 0 when no worker acted: worker ids start at 1, and the default lets those writes
    /// leave the column out.
    /// </summary>
    [DbColumn("worker_id", DbKind.Int32, Default = DbDefault.Zero)]
    public int WorkerId { get; init; }

    /// <summary>
    /// When the event was written; rendered server-side via <see cref="DbDefault.UtcNow"/> in the same
    /// transaction as the state mutation. It is not a commit instant and does not order commits: PostgreSQL's
    /// <c>now()</c> is transaction start and SQL Server's <c>SYSUTCDATETIME()</c> is statement time, so a long
    /// transaction commits after its own stamp.
    /// </summary>
    [DbColumn("created_at_utc", DbKind.UtcInstant, Default = DbDefault.UtcNow)]
    public DateTime CreatedAtUtc { get; init; }

    /// <summary>Kind of the subject the event is about; with <see cref="EntityId"/> it names one row of any table.</summary>
    [DbColumn("entity_code")]
    public EntityKind EntityCode { get; init; }

    /// <summary>
    /// The subject's numeric identity. It stays a unique address after the subject row is gone, because identity
    /// ids are never reused.
    /// </summary>
    [DbColumn("entity_id", DbKind.Int64)]
    public long EntityId { get; init; }

    /// <summary>What happened; decodes via the <c>event</c> family in code-families.md. Closed taxonomy.</summary>
    [DbColumn("event_code")]
    public EventCode EventCode { get; init; }

    /// <summary>
    /// The job's definition on job-subject events and the subject itself on definition events; supports
    /// analytics that group by job type without joining <c>jobs</c>, which retention deletes.
    /// </summary>
    [DbColumn("definition_id", DbKind.Int32)]
    public int? DefinitionId { get; init; }

    /// <summary>
    /// Tenant of the job on job-subject events, copied from <c>jobs.tenant_id</c> at emission; null when the job has
    /// none, and on tenant events, whose subject carries it.
    /// </summary>
    [DbColumn("tenant_id", DbKind.Int32)]
    public int? TenantId { get; init; }

    /// <summary>
    /// Root of the job's lineage tree on every job-subject event (the job's own id for root jobs,
    /// <c>jobs.lineage_root_job_id</c> for child jobs) and on alert events; the events list and <c>events_view</c>
    /// answer it with each event. No index leads with it.
    /// </summary>
    [DbColumn("lineage_root_job_id", DbKind.Int64)]
    public long? LineageRootJobId { get; init; }

    /// <summary>The attempt an attempt fact or note belongs to, copied from <c>jobs_state.execution_number</c>.</summary>
    [DbColumn("execution_number", DbKind.Int64)]
    public long? ExecutionNumber { get; init; }

    /// <summary>
    /// Wall-clock duration of a succeeded, failed, or yielded attempt in milliseconds, measured in code from start
    /// to finish; null otherwise, and on an orphaned attempt, which has no measured end. Registration caps the
    /// execution timeout and the worker clamps the measurement, so a duration always fits this int column.
    /// </summary>
    [DbColumn("duration_ms", DbKind.Int32)]
    public int? DurationMs { get; init; }

    /// <summary>
    /// How long the attempt waited to be claimed, in milliseconds: the claim instant minus the instant the attempt came
    /// due, both on the database clock. The attempt's completion writes it beside <see cref="DurationMs"/>, never
    /// negative and capped at this int column's range; null otherwise, and on an orphaned attempt, since no row keeps
    /// the instant its claim read.
    /// </summary>
    [DbColumn("wait_ms", DbKind.Int32)]
    public int? WaitMs { get; init; }

    /// <summary>Human text only, never a classification channel: a failure's message, an operator's note.</summary>
    [DbColumn("event_message", DbKind.UnicodeString, Size = 512)]
    public string? EventMessage { get; init; }

    /// <summary>
    /// Who performed the action: the operator the verb's caller acted as, as display text, or the job's ref
    /// on what its own handler did, a state reset or an alert it resolved; null on an event the engine or a worker
    /// writes, and when the operator is unknown.
    /// </summary>
    [DbColumn("actor", DbKind.UnicodeString, Size = 128)]
    public string? Actor { get; init; }

    /// <summary>
    /// Format id of <see cref="Details"/>; <c>0</c> means no payload. <c>ck_events_details_pair</c> enforces
    /// <c>(details_format_id = 0) = (details IS NULL)</c>; operator views decode format 1 (json) as UTF-8 text,
    /// while other formats stay opaque.
    /// </summary>
    [DbColumn("details_format_id", DbKind.Byte, Default = DbDefault.Zero)]
    public byte DetailsFormatId { get; init; }

    /// <summary>
    /// The machine-readable facts the code does not imply, encoded by the writer: JSON by default, with keys such as
    /// <c>reason</c>, <c>to</c>, and <c>schedule</c>. Small and rare; never job payload bytes.
    /// </summary>
    [DbColumn("details", DbKind.BinaryPayload)]
    public byte[]? Details { get; init; }
}
