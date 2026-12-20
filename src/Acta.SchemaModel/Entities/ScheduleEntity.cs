namespace Acta;

/// <summary>
/// One named recurring schedule of a definition, with its own identity: its declaration and operator lifecycle.
/// <c>(definition_id, schedule_name)</c> is the natural key the path <c>namespace/job/schedule</c> resolves to, and
/// registration keeps the row's identity across deploys; a renamed schedule is a new identity. The declaration
/// (expression, time zone, kind, misfire policy, description) is code-owned and refreshed by catalog upsert; an
/// operator pauses, resumes, and triggers, never edits timing. The cursor lives on <see cref="ScheduleStateEntity"/>,
/// so a fire's plain advance never rewrites this row.
/// </summary>
[DbTable("schedules")]
[DbPrimaryKey(Name = "pk_schedules", Columns = ["schedule_id"])]
[DbForeignKey(
    Name = "fk_schedules_jobs",
    Target = typeof(JobEntity),
    TargetColumn = "job_id",
    Column = "job_id",
    OnDelete = DbForeignKeyAction.NoAction
)]
[DbUniqueIndex(Name = "ux_schedules_definition_name", Columns = ["definition_id", "schedule_name"], Usage = "uniqueness")]
// A slot's schedules: the fire plan, the verbs, and retention read every schedule of one slot job.
[DbIndex(Name = "ix_schedules_job", Columns = ["job_id", "schedule_id"], Filter = "job_id IS NOT NULL", Usage = "read_api")]
// A tenant's schedules: its suspension and resume read them in every namespace, and a listing by tenant seeks them.
[DbIndex(
    Name = "ix_schedules_tenant",
    Columns = ["tenant_id", "namespace_id", "schedule_id"],
    Filter = "tenant_id IS NOT NULL",
    Usage = "read_api"
)]
[DbForeignKey(
    Name = "fk_schedules_definitions",
    Target = typeof(DefinitionEntity),
    TargetColumn = "definition_id",
    Column = "definition_id",
    OnDelete = DbForeignKeyAction.NoAction
)]
[DbForeignKey(
    Name = "fk_schedules_tenants",
    Target = typeof(TenantEntity),
    TargetColumn = "tenant_id",
    Column = "tenant_id",
    OnDelete = DbForeignKeyAction.NoAction
)]
[DbCheck(Name = "ck_schedules_paused_pair", Sql = "schedule_status_code = 30 OR paused_until_utc IS NULL")]
[DbCheck(Name = "ck_schedules_max_outstanding", Sql = "max_outstanding >= 1")]
[DbCheck(
    Name = "ck_schedules_expire_pair",
    Sql = "(expire_after_seconds IS NULL AND expire_action_code IS NULL) OR (expire_after_seconds IS NOT NULL AND expire_action_code IS NOT NULL)"
)]
[DbCheck(Name = "ck_schedules_expire_after", Sql = "expire_after_seconds IS NULL OR expire_after_seconds > 0")]
[DbCheck(Name = "ck_schedules_bounds", Sql = "start_at_utc IS NULL OR end_before_utc IS NULL OR start_at_utc < end_before_utc")]
[DbCheck(
    Name = "ck_schedules_input_pair",
    Sql = "(input_format_id IS NULL AND input IS NULL) OR (input_format_id = 0 AND input IS NULL) OR (input_format_id IS NOT NULL AND input_format_id <> 0 AND input IS NOT NULL)"
)]
[DbCheck(Name = "ck_schedules_dynamic_payload", Sql = "job_id IS NULL OR (tenant_id IS NULL AND input_format_id IS NULL)")]
internal sealed class ScheduleEntity : IEntity<int>
{
    /// <summary>
    /// Primary key and the schedule's identity, database-assigned at INSERT and never reused. <c>schedules_state</c>
    /// is keyed by it. Internal: the public selector is the three-part path.
    /// </summary>
    [DbColumn("schedule_id", DbKind.Int32)]
    public int Id { get; init; }

    /// <summary>
    /// The definition's namespace, written once at insert. The startup reconcile reads a namespace's schedules by it.
    /// </summary>
    [DbColumn("namespace_id", DbKind.Int32)]
    public int NamespaceId { get; init; }

    /// <summary>
    /// The permanent job this schedule fires, NULL for a PerOccurrence definition. The job owns its schedules, and
    /// retention deletes them with it.
    /// </summary>
    [DbColumn("job_id", DbKind.Int64)]
    public long? JobId { get; init; }

    /// <summary>
    /// The definition the schedule belongs to, written at INSERT and never mutated. With the name it is the key
    /// registration and the schedule verbs find the row by, with a permanent job or without.
    /// </summary>
    [DbColumn("definition_id", DbKind.Int32)]
    public int DefinitionId { get; init; }

    /// <summary>
    /// Operator-readable schedule name, unique within its definition. It matches the <c>[Schedule(name)]</c>
    /// attribute parameter. Kebab-case ASCII. The <c>sys.</c> prefix is reserved for system-owned schedule names, for
    /// parity with the other Name columns.
    /// </summary>
    [DbColumn("schedule_name", DbKind.AsciiString, Size = 128, CaseExact = true)]
    public string ScheduleName { get; init; } = default!;

    /// <summary>
    /// Ownership of this schedule: <see cref="ScheduleOrigin.Declared"/> (code-owned, reconciled on deploy) or
    /// <see cref="ScheduleOrigin.Dynamic"/> (runtime-owned via ISchedules, never modified or orphaned by deploy).
    /// </summary>
    [DbColumn("schedule_origin_code", Default = DbDefault.Ten)]
    public ScheduleOrigin Origin { get; init; }

    // ---------- Schedule expression (code-owned, refreshed by catalog upsert) ----------

    /// <summary>
    /// Cron or interval duration, human ("5m") or ISO 8601 ("PT5M"); <c>expression</c> holds the calendar's name when the
    /// kind is Calendar.
    /// </summary>
    [DbColumn("expression", DbKind.AsciiString, Size = 128, CaseExact = true)]
    public string Expression { get; set; } = default!;

    /// <summary>
    /// IANA tz id. "tz id" is the IANA standard term, a string-identifier exception to the integer-<c>_id</c>
    /// convention.
    /// </summary>
    [DbColumn("time_zone_id", DbKind.AsciiString, Size = 128)]
    public string TimeZoneId { get; set; } = default!;

    /// <summary>
    /// Whether <see cref="Expression"/> is a cron expression, an ISO 8601 interval, or a calendar's name. Set at compile
    /// time by the source generator and refreshed by catalog upsert.
    /// </summary>
    [DbColumn("expression_kind_code")]
    public ScheduleExpressionKind ExpressionKind { get; init; }

    /// <summary>
    /// MisfireStrategy policy when occurrences are missed during downtime (catch-up once vs. skip).
    /// </summary>
    [DbColumn("misfire_strategy_code")]
    public MisfireStrategy MisfireStrategy { get; init; }

    /// <summary>
    /// The instant an interval's ticks step from, written at the schedule's first registration and kept across
    /// deploys, so a late evaluation never shifts the sequence. NULL for a cron, which resolves in its zone.
    /// </summary>
    [DbColumn("interval_anchor_at_utc", DbKind.UtcInstant)]
    public DateTime? IntervalAnchorAtUtc { get; init; }

    /// <summary>
    /// <see cref="TimingFingerprint"/> of the declaration as registered: the expression, its kind, the zone id, the
    /// anchor, the availability calendar's name, and the bounds. A registration whose fingerprint matches leaves the cursor alone; one that differs is a
    /// timing change. A retire writes <c>retired</c>, so a build that registers the definition again retimes the schedule from now.
    /// </summary>
    [DbColumn("timing_fingerprint", DbKind.AsciiString, Size = 64)]
    public string TimingFingerprint { get; init; } = default!;

    /// <summary>
    /// How many admitted occurrences may be unsettled at once, from <c>[Schedule(MaxOutstanding)]</c>; a Permanent
    /// definition's schedules hold 1, the permanent job.
    /// </summary>
    [DbColumn("max_outstanding", DbKind.Int32)]
    public int MaxOutstanding { get; init; }

    /// <summary>What a due occurrence does while the schedule is at <see cref="MaxOutstanding"/>: wait or skip.</summary>
    [DbColumn("full_behavior_code")]
    public ScheduleFullBehavior FullBehavior { get; init; }

    /// <summary>
    /// The age past its instant an occurrence may reach before it expires unadmitted, from
    /// <c>[Schedule(ExpireAfter)]</c>; NULL means it never expires. Set together with <see cref="ExpireAction"/>.
    /// </summary>
    [DbColumn("expire_after_seconds", DbKind.Int32)]
    public int? ExpireAfterSeconds { get; init; }

    /// <summary>What follows an occurrence older than <see cref="ExpireAfterSeconds"/>, skipped either way: the schedule continues or pauses.</summary>
    [DbColumn("expire_action_code")]
    public ScheduleExpireAction? ExpireAction { get; init; }

    /// <summary>
    /// The name of the availability calendar the schedule observes, from <c>[Schedule(Availability)]</c>, whatever the
    /// expression kind; NULL means none. Like a calendar's name in <see cref="Expression"/>, it is all the row keeps of
    /// the binding: the name resolves afresh at every evaluation.
    /// </summary>
    [DbColumn("availability_calendar_name", DbKind.AsciiString, Size = 128, CaseExact = true)]
    public string? AvailabilityCalendarName { get; init; }

    /// <summary>
    /// The first instant an occurrence may fall on, from <c>[Schedule(StartAtUtc)]</c>; NULL means no lower bound. Part of
    /// the timing fingerprint.
    /// </summary>
    [DbColumn("start_at_utc", DbKind.UtcInstant)]
    public DateTime? StartAtUtc { get; init; }

    /// <summary>
    /// The instant from which no occurrence falls, exclusive, from <c>[Schedule(EndBeforeUtc)]</c>; NULL means no upper
    /// bound. The bound is on the occurrence's nominal time: an occurrence before it stays eligible for catch-up after
    /// it. Part of the timing fingerprint.
    /// </summary>
    [DbColumn("end_before_utc", DbKind.UtcInstant)]
    public DateTime? EndBeforeUtc { get; init; }

    // ---------- Dynamic targeting and input (PerOccurrence only) ----------

    /// <summary>
    /// Tenant assigned to each root job admitted by a PerOccurrence dynamic schedule; NULL when the schedule is
    /// tenant-less or fires a Permanent slot.
    /// </summary>
    [DbColumn("tenant_id", DbKind.Int32)]
    public int? TenantId { get; init; }

    /// <summary>
    /// Payload format id for a per-schedule input override on a PerOccurrence dynamic schedule; NULL falls back to
    /// <c>definitions.default_input_format_id</c>.
    /// </summary>
    [DbColumn("input_format_id", DbKind.Byte)]
    public byte? InputFormatId { get; init; }

    /// <summary>
    /// Encoded per-schedule input bytes paired with <see cref="InputFormatId"/> via <c>ck_schedules_input_pair</c>;
    /// NULL when inheriting the definition's default input or when the format is None.
    /// </summary>
    [DbColumn("input", DbKind.BinaryPayload)]
    public byte[]? Input { get; init; }

    // ---------- Operator lifecycle ----------

    /// <summary>
    /// Lifecycle state. <c>Active</c> schedules fire; <c>Paused</c> ones do not, and keep their cursor;
    /// <c>Orphaned</c> marks a row whose declaration disappeared, which admission ignores. A
    /// re-declared orphan resets to <c>Active</c>, dropping any pause: a schedule that came back warrants a fresh
    /// operator decision.
    /// </summary>
    [DbColumn("schedule_status_code")]
    public ScheduleStatus Status { get; set; }

    /// <summary>
    /// When a timed pause expires. NULL means an indefinite pause (resume is operator-driven) or not
    /// paused. While set, the schedule's next evaluation is this instant, so the admission engine wakes to end the
    /// pause: it flips the row back to <c>Active</c> and its misfire policy decides the window as of the pause's end.
    /// </summary>
    [DbColumn("paused_until_utc", DbKind.UtcInstant)]
    public DateTime? PausedUntilUtc { get; set; }

    // ---------- Description / operator note ----------

    /// <summary>
    /// Dev-authored explanation of the schedule from the [Schedule] attribute; NULL when the
    /// attribute sets none. Distinct from <see cref="PauseMessage"/>, which is operator-written.
    /// </summary>
    [DbColumn("description", DbKind.UnicodeString, Size = 512)]
    public string? Description { get; internal set; }

    /// <summary>
    /// The operator's reason for the current pause, the same reasonMessage text the audit event records, kept on
    /// the row so a paused schedule explains itself. NULL whenever the row is not Paused: resume, an elapsed timed
    /// pause, and orphaning clear it; events keep the history.
    /// </summary>
    [DbColumn("pause_message", DbKind.UnicodeString, Size = 512)]
    public string? PauseMessage { get; set; }

    /// <summary>When the schedule row was created. Set server-side.</summary>
    [DbColumn("created_at_utc", DbKind.UtcInstant, Default = DbDefault.UtcNow)]
    public DateTime CreatedAtUtc { get; set; }

    /// <summary>When this row was last written; a plain advance writes only the cursor row.</summary>
    [DbColumn("modified_at_utc", DbKind.UtcInstant, Default = DbDefault.UtcNow)]
    public DateTime ModifiedAtUtc { get; set; }

    /// <summary>
    /// Optimistic-concurrency token, bumped by every write to this row: a pause or resume, a registration that changes
    /// the declaration, and the admission pass that ends an elapsed timed pause. A plain admission writes only the
    /// cursor row, at the version its own plan read, so an operator verb that lands mid-pass makes it replan.
    /// </summary>
    [DbColumn("version", DbKind.Int64, Default = DbDefault.Zero)]
    [DbConcurrencyToken]
    public long Version { get; set; }
}
