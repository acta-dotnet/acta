namespace Acta;

/// <summary>
/// The live job policy: one row per definition, the single source of truth for every per-job policy.
/// Each policy field is a <b>default</b> (code-owned, synced from <c>[Job]</c>) paired with a nullable
/// <b>override</b> (operator-edited, NULL = none); the <b>effective</b> value is
/// <c>COALESCE(&lt;field&gt;_override, &lt;field&gt;)</c>, database-generated and never independently
/// writable; the providers that support generated columns persist them.
/// Identity, the type contract, and formats are code-fixed (no override). One entity, never split.
/// Rows are never deleted: a definition is retired, not removed (<see cref="Status"/>), which is why a job and an
/// event name their definition without a foreign key.
/// </summary>
[DbTable("definitions")]
[DbPrimaryKey(Name = "pk_definitions", Columns = ["definition_id"])]
[DbUniqueIndex(Name = "ux_definitions_namespace_name", Columns = ["namespace_id", "definition_name"], Usage = "uniqueness")]
// The one code column held to its values: see JobStateEntity's ck_jobs_state_priority_band.
[DbCheck(Name = "ck_definitions_priority_band", Sql = "job_priority_code IN (10, 50, 70, 90, 100)")]
[DbCheck(
    Name = "ck_definitions_priority_band_override",
    Sql = "job_priority_code_override IS NULL OR job_priority_code_override IN (10, 50, 70, 90, 100)"
)]
// A job's failure count stops at 32767, so a larger limit would never be reached.
[DbCheck(Name = "ck_definitions_max_attempts", Sql = "max_attempts BETWEEN 1 AND 32767")]
[DbCheck(Name = "ck_definitions_max_attempts_override", Sql = "max_attempts_override IS NULL OR max_attempts_override BETWEEN 1 AND 32767")]
// The ceilings of a concurrency limit and of an execution timeout are JobDefinitionRegistration's
// MaxConcurrencyLimit and MaxExecutionTimeoutSeconds, which say why.
[DbCheck(Name = "ck_definitions_concurrency_limit", Sql = "concurrency_limit IS NULL OR concurrency_limit BETWEEN 1 AND 1024")]
[DbCheck(
    Name = "ck_definitions_concurrency_limit_override",
    Sql = "concurrency_limit_override IS NULL OR concurrency_limit_override BETWEEN 1 AND 1024"
)]
[DbCheck(Name = "ck_definitions_execution_timeout", Sql = "execution_timeout_seconds BETWEEN 1 AND 2147483")]
[DbCheck(
    Name = "ck_definitions_execution_timeout_override",
    Sql = "execution_timeout_seconds_override IS NULL OR execution_timeout_seconds_override BETWEEN 1 AND 2147483"
)]
[DbCheck(Name = "ck_definitions_deadline", Sql = "deadline_seconds >= 0")]
[DbCheck(Name = "ck_definitions_deadline_override", Sql = "deadline_seconds_override IS NULL OR deadline_seconds_override >= 0")]
[DbCheck(Name = "ck_definitions_retention", Sql = "retention_seconds >= 0")]
[DbCheck(Name = "ck_definitions_retention_override", Sql = "retention_seconds_override IS NULL OR retention_seconds_override >= 0")]
[DbCheck(
    Name = "ck_definitions_default_input_pair",
    Sql = "(default_input_format_id = 0 AND default_input IS NULL) OR (default_input_format_id <> 0 AND default_input IS NOT NULL)"
)]
internal sealed class DefinitionEntity : IEntity<int>
{
    // ---------- FRONT: identity + control (stable, read first) ----------

    /// <summary>
    /// Surrogate PK referenced by <c>jobs.definition_id</c>, <c>events.definition_id</c>, and
    /// <c>schedules.definition_id</c>.
    /// </summary>
    [DbColumn("definition_id", DbKind.Int32)]
    public int Id { get; init; }

    /// <summary>
    /// Owning service's namespace; logical FK to <c>namespaces.namespace_id</c> (no enforced FK, SP-side
    /// validation).
    /// </summary>
    [DbColumn("namespace_id", DbKind.Int32)]
    public int NamespaceId { get; init; }

    /// <summary>
    /// Operator-facing kebab-case identifier; the natural key together with the namespace.
    /// </summary>
    [DbColumn("definition_name", DbKind.AsciiString, Size = 128, CaseExact = true)]
    public string DefinitionName { get; init; } = default!;

    /// <summary>
    /// Lifecycle of this definition (<c>Active</c> / <c>Retired</c>); enqueue is rejected at the DB
    /// boundary by <c>enqueue_jobs</c> when not <c>Active</c>. No override. Registration writes
    /// <c>Active</c> and nothing else: <c>Retired</c> is written only by the operator retire verb, never
    /// by registration, so a definition absent from a manifest keeps running.
    /// </summary>
    [DbColumn("definition_status_code")]
    public DefinitionStatus Status { get; internal set; }

    /// <summary>
    /// SHA-256 hex over everything the code declares for the job: all code-owned columns (policy defaults + contract +
    /// formats) and the schedules it declares for the deploying environment, computed C#-side
    /// at registration. Drives the write short-circuit: the C# gate compares this against the stored
    /// value and only sends rows whose hash differs (or that are new / not Active) into the upsert.
    /// Operator override columns are NOT part of this hash, so overrides survive re-sync. Identity-adjacent
    /// control field: which code-version wrote this row.
    /// </summary>
    [DbColumn("definition_hash", DbKind.AsciiString, Size = 128)]
    public string DefinitionHash { get; internal set; } = default!;

    /// <summary>
    /// The app version whose deploy first wrote the definition (<c>JobsOptions.DeploymentVersion</c>). Set on insert and
    /// never updated, so it names the release that introduced the job.
    /// </summary>
    [DbColumn("created_deployment_version", DbKind.AsciiString, Size = 128, CaseExact = true)]
    public string CreatedDeploymentVersion { get; init; } = default!;

    // ---------- Code-fixed type contract + formats (synced from [Job]; NO override) ----------

    /// <summary>
    /// CLR full type name of the <c>[Job]</c> handler's input contract, generic arguments without assembly
    /// versions, as its code spells it: shown to operators and compared at deploy to warn of a contract change.
    /// Dispatch reads the handler's type in memory, never this column.
    /// </summary>
    [DbColumn("input_type_name", DbKind.UnicodeString, Size = 512)]
    public string InputTypeName { get; internal set; } = default!;

    /// <summary>
    /// Default payload format id for input payloads enqueued against this definition; stamped into
    /// <c>Job.InputFormatId</c> at enqueue.
    /// </summary>
    [DbColumn("input_format_id", DbKind.Byte)]
    public byte InputFormatId { get; internal set; }

    /// <summary>
    /// Default input payload format name, from the handler's <c>[Job(Format = "...")]</c> or
    /// <c>[Job(InputFormat = "...")]</c> declaration; resolved against registered serializers at startup.
    /// </summary>
    [DbColumn("input_format_name", DbKind.AsciiString, Size = 128)]
    public string InputFormatName { get; internal set; } = default!;

    /// <summary>
    /// CLR full type name of the handler's result contract, generic arguments without assembly versions;
    /// null for void handlers.
    /// </summary>
    [DbColumn("result_type_name", DbKind.UnicodeString, Size = 512)]
    public string? ResultTypeName { get; internal set; }

    /// <summary>
    /// Default payload format id for execution results; stamped into <c>jobs_state.result_format_id</c>
    /// on success.
    /// </summary>
    [DbColumn("result_format_id", DbKind.Byte)]
    public byte ResultFormatId { get; internal set; }

    /// <summary>
    /// Default payload format name for execution results; mirrors <see cref="InputFormatName"/>.
    /// </summary>
    [DbColumn("result_format_name", DbKind.AsciiString, Size = 128)]
    public string ResultFormatName { get; internal set; } = default!;

    /// <summary>
    /// Whether jobs of this definition must, may, or must not carry a tenant; enforced by the enqueue
    /// routines. Code-fixed like the type contract (no operator override triple): the requirement is
    /// contract-adjacent, and an operator flip would break handler assumptions about tenant scope.
    /// </summary>
    [DbColumn("tenant_requirement_code")]
    public TenantRequirement TenantRequirement { get; internal set; }

    /// <summary>
    /// The durable names the job's handler records, as the deploying build read them: the descriptor's
    /// <c>DurableNames</c> text as given, or every kind unknown when no generator read the handler. Code-owned and part of
    /// <see cref="DefinitionHash"/>, so a build whose names changed rewrites the definition.
    /// </summary>
    [DbColumn("manifest", DbKind.UnicodeString, Size = -1)]
    public string Manifest { get; internal set; } = default!;

    /// <summary>
    /// The JSON skeleton of the job's input, as the deploying build's descriptor carries it in <c>InputTemplateJson</c>;
    /// NULL when the descriptor has none. Code-owned and part of <see cref="DefinitionHash"/>, so a build whose template
    /// changed rewrites the definition, but no part of the contract a deploy compares for drift.
    /// </summary>
    [DbColumn("input_template_json", DbKind.UnicodeString, Size = -1)]
    public string? InputTemplateJson { get; internal set; }

    // ---------- Policy (triples: default, operator _override, DB-computed _effective) ----------
    // Convention: each code-owned default is bare-named; its operator override is the same name +
    // "_override" (nullable, NULL = inherit); its effective value is a generated column
    // "_effective" = COALESCE(override, default), computed by the DB and read-only here. Read sites
    // select the _effective column. To add a policy field, insert its default + _override + _effective
    // triple here, in the same position.

    /// <summary>
    /// Default priority for Jobs enqueued from this definition; per-instance overrides apply at
    /// enqueue and post-enqueue.
    /// </summary>
    [DbColumn("job_priority_code")]
    public JobPriority Priority { get; internal set; }

    /// <summary>Operator override of <see cref="Priority"/>; NULL = inherit the default.</summary>
    [DbColumn("job_priority_code_override")]
    public JobPriority? PriorityOverride { get; internal set; }

    /// <summary>Effective priority (DB-computed); read-only.</summary>
    [DbColumn("job_priority_code_effective", Generated = "COALESCE(job_priority_code_override, job_priority_code)")]
    public JobPriority PriorityEffective { get; internal set; }

    /// <summary>
    /// Cap on consecutive failures before terminal <c>Status = Failed</c> for one-off jobs; resets on
    /// success. Permanent jobs never terminalize on the count (MaxAttempts is the one-off budget only).
    /// </summary>
    [DbColumn("max_attempts", DbKind.Int32)]
    public int MaxAttempts { get; internal set; }

    /// <summary>Operator override of <see cref="MaxAttempts"/>; NULL = inherit the default.</summary>
    [DbColumn("max_attempts_override", DbKind.Int32)]
    public int? MaxAttemptsOverride { get; internal set; }

    /// <summary>Effective max-attempts (DB-computed); read-only.</summary>
    [DbColumn("max_attempts_effective", DbKind.Int32, Generated = "COALESCE(max_attempts_override, max_attempts)")]
    public int MaxAttemptsEffective { get; internal set; }

    /// <summary>
    /// How many attempts of this definition may execute at once, 1..1024; NULL means no limit unless
    /// the job row carries a concurrency key, which alone admits one at a time. Nullable where the
    /// other defaults are not: "no limit" is a real state of the policy, not a sentinel number.
    /// </summary>
    [DbColumn("concurrency_limit", DbKind.Int32)]
    public int? ConcurrencyLimit { get; internal set; }

    /// <summary>Operator override of <see cref="ConcurrencyLimit"/>; NULL = inherit the default.</summary>
    [DbColumn("concurrency_limit_override", DbKind.Int32)]
    public int? ConcurrencyLimitOverride { get; internal set; }

    /// <summary>Effective concurrency limit (DB-computed); read-only. NULL when neither is set.</summary>
    [DbColumn("concurrency_limit_effective", DbKind.Int32, Generated = "COALESCE(concurrency_limit_override, concurrency_limit)")]
    public int? ConcurrencyLimitEffective { get; internal set; }

    /// <summary>
    /// How often attempts of this definition may start, as <c>N/s</c> / <c>N/m</c> / <c>N/h</c>; NULL
    /// means no rate limit. Metered on <see cref="RateName"/> through the GCRA meter, a rate row of
    /// <c>locks</c> in the namespace named for it, so no table carries a counter.
    /// </summary>
    [DbColumn("rate_limit", DbKind.AsciiString, Size = 16)]
    public string? RateLimit { get; internal set; }

    /// <summary>Operator override of <see cref="RateLimit"/>; NULL = inherit the default.</summary>
    [DbColumn("rate_limit_override", DbKind.AsciiString, Size = 16)]
    public string? RateLimitOverride { get; internal set; }

    /// <summary>Effective rate limit (DB-computed); read-only. NULL when neither is set.</summary>
    [DbColumn("rate_limit_effective", DbKind.AsciiString, Size = 16, Generated = "COALESCE(rate_limit_override, rate_limit)")]
    public string? RateLimitEffective { get; internal set; }

    /// <summary>
    /// Which meter <see cref="RateLimit"/> spends from; NULL means the definition name. Code-owned and
    /// deliberately without an override triple: moving a definition to another meter changes which
    /// definitions it competes with, which is a contract change rather than an operator dial.
    /// Definitions sharing a key must declare the same rate, which registration enforces.
    /// </summary>
    [DbColumn("rate_name", DbKind.AsciiString, Size = 128, CaseExact = true)]
    public string? RateName { get; internal set; }

    /// <summary>
    /// Default lane for this definition's jobs, used when an enqueue names none; an enqueue lane
    /// overrides it but cannot clear it. NULL means unlaned. Code-owned and deliberately without an
    /// override triple, like <see cref="RateName"/>: a lane decides ordering, a contract rather than an
    /// operator dial. Stored canonical, like <c>lanes.lane_name</c>.
    /// </summary>
    [DbColumn("lane_name", DbKind.AsciiString, Size = 128, CaseExact = true)]
    public string? LaneName { get; internal set; }

    /// <summary>
    /// Retry backoff policy as an Acta backoff expression, e.g. <c>"1m..8h x2 ~10%"</c>. Resolved to a
    /// concrete expression at registration (framework default <c>"1m..1d x2 ~10%"</c> when the attribute sets
    /// none); parsed by workers, never by SQL.
    /// </summary>
    [DbColumn("backoff", DbKind.UnicodeString, Size = 64)]
    public string Backoff { get; internal set; } = default!;

    /// <summary>Operator override of <see cref="Backoff"/>; NULL = inherit. Validated as a parseable expression at write.</summary>
    [DbColumn("backoff_override", DbKind.UnicodeString, Size = 64)]
    public string? BackoffOverride { get; internal set; }

    /// <summary>Effective backoff expression (DB-computed); read-only.</summary>
    [DbColumn("backoff_effective", DbKind.UnicodeString, Size = 64, Generated = "COALESCE(backoff_override, backoff)")]
    public string BackoffEffective { get; internal set; } = default!;

    /// <summary>
    /// Per-attempt wall-clock cap; cancels the handler's <c>CancellationToken</c> when exceeded.
    /// Does not span retries. Capped so a duration always fits <c>events.duration_ms</c>.
    /// </summary>
    [DbColumn("execution_timeout_seconds", DbKind.Int32)]
    public int ExecutionTimeoutSeconds { get; internal set; }

    /// <summary>Operator override of <see cref="ExecutionTimeoutSeconds"/>; NULL = inherit.</summary>
    [DbColumn("execution_timeout_seconds_override", DbKind.Int32)]
    public int? ExecutionTimeoutSecondsOverride { get; internal set; }

    /// <summary>Effective execution timeout (DB-computed); read-only.</summary>
    [DbColumn(
        "execution_timeout_seconds_effective",
        DbKind.Int32,
        Generated = "COALESCE(execution_timeout_seconds_override, execution_timeout_seconds)"
    )]
    public int ExecutionTimeoutSecondsEffective { get; internal set; }

    /// <summary>
    /// Whole-job deadline in seconds from creation. 0 means no deadline.
    /// </summary>
    [DbColumn("deadline_seconds", DbKind.Int32)]
    public int DeadlineSeconds { get; internal set; }

    /// <summary>Operator override of <see cref="DeadlineSeconds"/>; NULL = inherit.</summary>
    [DbColumn("deadline_seconds_override", DbKind.Int32)]
    public int? DeadlineSecondsOverride { get; internal set; }

    /// <summary>Effective deadline (DB-computed); read-only.</summary>
    [DbColumn("deadline_seconds_effective", DbKind.Int32, Generated = "COALESCE(deadline_seconds_override, deadline_seconds)")]
    public int DeadlineSecondsEffective { get; internal set; }

    /// <summary>
    /// How the engine treats a job past its deadline.
    /// </summary>
    [DbColumn("deadline_behavior_code")]
    public DeadlineBehavior DeadlineBehavior { get; internal set; }

    /// <summary>Operator override of <see cref="DeadlineBehavior"/>; NULL = inherit.</summary>
    [DbColumn("deadline_behavior_code_override")]
    public DeadlineBehavior? DeadlineBehaviorOverride { get; internal set; }

    /// <summary>Effective deadline behavior (DB-computed); read-only.</summary>
    [DbColumn("deadline_behavior_code_effective", Generated = "COALESCE(deadline_behavior_code_override, deadline_behavior_code)")]
    public DeadlineBehavior DeadlineBehaviorEffective { get; internal set; }

    /// <summary>
    /// How long terminal <c>Job</c> rows are kept before <c>sys.retention</c> deletes them.
    /// </summary>
    [DbColumn("retention_seconds", DbKind.Int32)]
    public int JobRetentionSeconds { get; internal set; }

    /// <summary>Operator override of <see cref="JobRetentionSeconds"/>; NULL = inherit.</summary>
    [DbColumn("retention_seconds_override", DbKind.Int32)]
    public int? JobRetentionSecondsOverride { get; internal set; }

    /// <summary>Effective retention (DB-computed); read-only.</summary>
    [DbColumn("retention_seconds_effective", DbKind.Int32, Generated = "COALESCE(retention_seconds_override, retention_seconds)")]
    public int JobRetentionSecondsEffective { get; internal set; }

    /// <summary>
    /// Controls <c>events</c> recording (<c>Failures</c> / <c>Audit</c>) on hot-path state mutations; every
    /// level records the events the alert projector reads.
    /// </summary>
    [DbColumn("event_recording_code")]
    public EventRecording EventRecording { get; internal set; }

    /// <summary>Operator override of <see cref="EventRecording"/>; NULL = inherit.</summary>
    [DbColumn("event_recording_code_override")]
    public EventRecording? EventRecordingOverride { get; internal set; }

    /// <summary>Effective event recording (DB-computed); read-only.</summary>
    [DbColumn("event_recording_code_effective", Generated = "COALESCE(event_recording_code_override, event_recording_code)")]
    public EventRecording EventRecordingEffective { get; internal set; }

    /// <summary>
    /// Automatic-alert behavior for state-mutating operations (<c>None</c> / <c>OnFailure</c> /
    /// <c>Info</c> / <c>OnFinalFailure</c> / <c>Critical</c>).
    /// </summary>
    [DbColumn("alert_profile_code")]
    public AlertProfile AlertProfile { get; internal set; }

    /// <summary>Operator override of <see cref="AlertProfile"/>; NULL = inherit.</summary>
    [DbColumn("alert_profile_code_override")]
    public AlertProfile? AlertProfileOverride { get; internal set; }

    /// <summary>Effective alert profile (DB-computed); read-only.</summary>
    [DbColumn("alert_profile_code_effective", Generated = "COALESCE(alert_profile_code_override, alert_profile_code)")]
    public AlertProfile AlertProfileEffective { get; internal set; }

    /// <summary>
    /// What a firing that fails for good does to the definition's schedules (<c>Continue</c> /
    /// <c>Pause</c>). Code-owned and deliberately without an override triple.
    /// </summary>
    [DbColumn("firing_failure_policy_code")]
    public FiringFailurePolicy FiringFailurePolicy { get; internal set; }

    /// <summary>
    /// How the definition's schedules deliver its work (one <c>Permanent</c> job / <c>PerOccurrence</c> roots).
    /// Code-owned, without an override triple, and immutable once registered: a deploy refuses a changed mode.
    /// </summary>
    [DbColumn("scheduled_delivery_code")]
    public ScheduledDelivery ScheduledDelivery { get; internal set; }

    /// <summary>
    /// The descriptor's default input, serialized at registration: the bytes a per-occurrence
    /// root is created with, copied at admission on any host, whether or not it holds the handler. Format 0 with no
    /// bytes for a definition that takes no input.
    /// </summary>
    [DbColumn("default_input_format_id", DbKind.Byte, Default = DbDefault.Zero)]
    public byte DefaultInputFormatId { get; internal set; }

    /// <summary>The default input's bytes; NULL when the format is none.</summary>
    [DbColumn("default_input", DbKind.BinaryPayload)]
    public byte[]? DefaultInput { get; internal set; }

    /// <summary>
    /// Channel that automatic alerts route to; must resolve to a startup-configured alert channel at
    /// delivery / config-validation time. The database stores only this logical routing name.
    /// </summary>
    [DbColumn("alert_channel_name", DbKind.AsciiString, Size = 128, CaseExact = true)]
    public string? AlertChannelName { get; internal set; }

    /// <summary>Operator override of <see cref="AlertChannelName"/>; NULL = inherit.</summary>
    [DbColumn("alert_channel_name_override", DbKind.AsciiString, Size = 128, CaseExact = true)]
    public string? AlertChannelNameOverride { get; internal set; }

    /// <summary>Effective alert channel (DB-computed); read-only. Nullable when neither is set.</summary>
    [DbColumn(
        "alert_channel_name_effective",
        DbKind.AsciiString,
        Size = 128,
        CaseExact = true,
        Generated = "COALESCE(alert_channel_name_override, alert_channel_name)"
    )]
    public string? AlertChannelNameEffective { get; internal set; }

    /// <summary>
    /// Runbook URL surfaced on alerts and the operator dashboard.
    /// </summary>
    [DbColumn("runbook_url", DbKind.AsciiString, Size = 512)]
    public string? RunbookUrl { get; internal set; }

    /// <summary>Operator override of <see cref="RunbookUrl"/>; NULL = inherit.</summary>
    [DbColumn("runbook_url_override", DbKind.AsciiString, Size = 512)]
    public string? RunbookUrlOverride { get; internal set; }

    /// <summary>Effective runbook URL (DB-computed); read-only. Nullable when neither is set.</summary>
    [DbColumn("runbook_url_effective", DbKind.AsciiString, Size = 512, Generated = "COALESCE(runbook_url_override, runbook_url)")]
    public string? RunbookUrlEffective { get; internal set; }

    /// <summary>Human display label from the [Job] attribute; NULL when the attribute sets none.</summary>
    [DbColumn("display_name", DbKind.UnicodeString, Size = 128)]
    public string? DisplayName { get; internal set; }

    /// <summary>Operator override of <see cref="DisplayName"/>; NULL = inherit.</summary>
    [DbColumn("display_name_override", DbKind.UnicodeString, Size = 128)]
    public string? DisplayNameOverride { get; internal set; }

    /// <summary>Effective display label (DB-computed); read-only. Nullable when neither is set.</summary>
    [DbColumn("display_name_effective", DbKind.UnicodeString, Size = 128, Generated = "COALESCE(display_name_override, display_name)")]
    public string? DisplayNameEffective { get; internal set; }

    /// <summary>Operator-facing description from the [Job] attribute; NULL when the attribute sets none.</summary>
    [DbColumn("description", DbKind.UnicodeString, Size = 512)]
    public string? Description { get; internal set; }

    /// <summary>Operator override of <see cref="Description"/>; NULL = inherit.</summary>
    [DbColumn("description_override", DbKind.UnicodeString, Size = 512)]
    public string? DescriptionOverride { get; internal set; }

    /// <summary>Effective description (DB-computed); read-only. Nullable when neither is set.</summary>
    [DbColumn("description_effective", DbKind.UnicodeString, Size = 512, Generated = "COALESCE(description_override, description)")]
    public string? DescriptionEffective { get; internal set; }

    // ---------- TAIL: audit bookkeeping (boilerplate, rarely sought) ----------

    /// <summary>When the definition row was first registered. Set server-side.</summary>
    [DbColumn("created_at_utc", DbKind.UtcInstant, Default = DbDefault.UtcNow)]
    public DateTime CreatedAtUtc { get; set; }

    /// <summary>
    /// When the definition row was last updated (registration or operator override edit). Set
    /// server-side on every mutation; keys the per-namespace definition reload tick.
    /// </summary>
    [DbColumn("modified_at_utc", DbKind.UtcInstant, Default = DbDefault.UtcNow)]
    public DateTime ModifiedAtUtc { get; set; }

    /// <summary>
    /// Optimistic-concurrency token; SPs manually increment via <c>SET version = version + 1</c>
    /// on every UPDATE.
    /// </summary>
    [DbColumn("version", DbKind.Int64, Default = DbDefault.Zero)]
    [DbConcurrencyToken]
    public long Version { get; set; }
}
