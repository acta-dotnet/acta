namespace Acta;

internal static partial class ActaSchema
{
    internal static partial class Sql
    {
        /// <summary>
        /// access_job_checkpoint dispatch discriminator (AccessJobCheckpointAction); never persisted.
        /// </summary>
        public static readonly DbValueSpec<short> CheckpointAction = new("p_action", DbKind.Int16);

        public static readonly DbValueSpec<int> ClaimLimit = new("p_claim_limit", DbKind.Int32);

        public static readonly DbValueSpec<int> ClaimLockKey = new("p_claim_lock_key", DbKind.Int32);

        public static readonly DbValueSpec<DateTime?> ClaimFromUtc = new("p_claim_from_utc", DbKind.UtcInstant);

        public static readonly DbValueSpec<byte?> ClaimFromPriority = new("p_claim_from_priority", DbKind.Byte);

        /// <summary>
        /// Worker start: whether a namespace with a recorded deployment admits only the versions that deployed there.
        /// False for <c>jobs debug</c>, which runs a stored job from any build.
        /// </summary>
        public static readonly DbValueSpec<bool> RequiresDeployment = new("p_requires_deployment", DbKind.Boolean);

        /// <summary>The namespaces a deploy opens, as a JSON array of names. The operation SQL parses it provider-locally.</summary>
        public static readonly DbValueSpec<string> NamespaceNamesJson = new("p_namespace_names", DbKind.UnicodeString, -1);

        /// <summary>The definitions a read names, as a JSON array of names. The operation SQL parses it provider-locally.</summary>
        public static readonly DbValueSpec<string> DefinitionNamesJson = new("p_definition_names", DbKind.UnicodeString, -1);

        /// <summary>The workers a release takes, as a JSON array of ids. The operation SQL parses it provider-locally.</summary>
        public static readonly DbValueSpec<string?> WorkerIdsJson = new("p_worker_ids", DbKind.UnicodeString, -1);

        /// <summary>The children a map looks for, as a JSON array of their names. The operation SQL parses it provider-locally.</summary>
        public static readonly DbValueSpec<string> ChildNamesJson = new("p_child_names", DbKind.UnicodeString, -1);

        /// <summary>The child latch names a group wait preloads, as a JSON array of checkpoint names. The operation SQL parses it provider-locally.</summary>
        public static readonly DbValueSpec<string> LatchNamesJson = new("p_names", DbKind.UnicodeString, -1);

        /// <summary>The refs a lookup reads, as a JSON array of uuids. The operation SQL parses it provider-locally.</summary>
        public static readonly DbValueSpec<string> JobRefsJson = new("p_job_refs", DbKind.UnicodeString, -1);

        /// <summary>
        /// The executions a read answers the results of, as a JSON array of job id and execution number. The operation
        /// SQL parses it provider-locally.
        /// </summary>
        public static readonly DbValueSpec<string> ExecutionsJson = new("p_executions", DbKind.UnicodeString, -1);

        /// <summary>The largest result, in bytes, a read of several results answers.</summary>
        public static readonly DbValueSpec<int> MaxResultBytes = new("p_max_result_bytes", DbKind.Int32);

        /// <summary>
        /// start_job_step at-most-once switch: when true, a re-entered pending step is terminalized
        /// Interrupted rather than re-invoked. Passed in each call; never persisted on the row.
        /// </summary>
        public static readonly DbValueSpec<bool> AtMostOnce = new("p_at_most_once", DbKind.Boolean);

        public static readonly DbValueSpec<int> LeaseTtlSeconds = new("p_lease_ttl_seconds", DbKind.Int32);

        /// <summary>How many slots the counted key has; AcquireLockSlot scans 0..n-1 in order.</summary>
        public static readonly DbValueSpec<int> LockSlotCount = new("p_slot_count", DbKind.Int32);

        /// <summary>
        /// Whole milliseconds between two rate starts; reserve_rate moves the meter's booking state by exactly
        /// this much per new job and its start state per start. At least 1, which caps a declared rate at 1000 per second.
        /// </summary>
        public static readonly DbValueSpec<int> RateIntervalMilliseconds = new("p_rate_interval_ms", DbKind.Int32);

        /// <summary>How many starts an idle meter may allow back to back: the declared count.</summary>
        public static readonly DbValueSpec<int> RateBurst = new("p_rate_burst", DbKind.Int32);

        /// <summary>
        /// How long past its turn a job's turn row is kept from the sweep. The caller passes
        /// <c>RuntimeJobContext.RateReservationGraceSeconds</c>, a constant, since the turn is decoded as the
        /// expiry less this grace; a job back after it finds its turn swept and is metered again.
        /// </summary>
        public static readonly DbValueSpec<int> RateGraceSeconds = new("p_grace_seconds", DbKind.Int32);

        /// <summary>How long past its own expiry the dead-worker sweep leaves a live worker.</summary>
        public static readonly DbValueSpec<int> PastExpirySeconds = new("p_past_expiry_seconds", DbKind.Int32);

        /// <summary>
        /// enqueue_job's parent fence: the execution number and worker of the parent attempt starting the child, both
        /// NULL for an enqueue no handler makes. Set, they hold the insert to that attempt (docs/sql-internals.md,
        /// "Execution fence").
        /// </summary>
        public static readonly DbValueSpec<long?> ParentExecutionNumber = new("p_parent_execution_number", DbKind.Int64);

        public static readonly DbValueSpec<int?> ParentWorkerId = new("p_parent_worker_id", DbKind.Int32);

        /// <summary>
        /// CancelJob's fence: the attempt of the ancestor whose expired child wait cancels this subtree, all NULL for an
        /// operator's or the engine's cancel. Set, they hold the cancel to that attempt (docs/sql-internals.md,
        /// "Execution fence").
        /// </summary>
        public static readonly DbValueSpec<long?> FenceJobId = new("p_fence_job_id", DbKind.Int64);

        /// <summary>
        /// raise_job_signal's child-latch guard: the child whose latch is raised and the terminal status the raise reports,
        /// both NULL for any other raise. The raise writes nothing when the child holds another status now.
        /// </summary>
        public static readonly DbValueSpec<Guid?> ChildJobRef = new("p_child_job_ref", DbKind.Guid);

        public static readonly DbValueSpec<byte?> ChildStatus = new("p_child_status", DbKind.Byte);

        public static readonly DbValueSpec<long?> FenceExecutionNumber = new("p_fence_execution_number", DbKind.Int64);

        public static readonly DbValueSpec<int?> FenceWorkerId = new("p_fence_worker_id", DbKind.Int32);

        /// <summary>
        /// CancelJob's walk guard: the job whose descendants a walk cancels, NULL for any other cancel. Set, the cancel
        /// lands only while that job is still Cancelled; a restart since takes the walk's reason away, and the cancel
        /// raises instead, which ends the walk.
        /// </summary>
        public static readonly DbValueSpec<long?> WalkRootJobId = new("p_walk_root_job_id", DbKind.Int64);

        /// <summary>
        /// extend_worker_leases drain flag: true flips an Active worker to Draining as the heartbeat
        /// refreshes its leases, so a graceful stop surfaces the draining phase without a dedicated routine.
        /// </summary>
        public static readonly DbValueSpec<bool> Draining = new("p_draining", DbKind.Boolean);

        /// <summary>
        /// arm_or_consume_job_sleep_timer: the wait length / absolute resume instant the routine resolves to
        /// a stored due_at_utc under a job-level lock.
        /// </summary>
        public static readonly DbValueSpec<int?> SleepDelaySeconds = new("p_delay_seconds", DbKind.Int32);

        public static readonly DbValueSpec<DateTime?> SleepResumeAtUtc = new("p_resume_at_utc", DbKind.UtcInstant);

        /// <summary>
        /// wait_job_signal: the bounded wait's length in DB-clock seconds, resolved to the checkpoint's absolute
        /// due_at_utc only when the Pending row is first inserted. Null arms an unbounded wait, and a
        /// re-entry never re-reads it, which is what makes replay unable to extend the expiration.
        /// </summary>
        public static readonly DbValueSpec<int?> WaitTimeoutSeconds = new("p_timeout_seconds", DbKind.Int32);

        /// <summary>
        /// The step record's outcome discriminator: a success records the result, and a failure, which only an
        /// at-most-once body records, terminalizes the step Failed.
        /// </summary>
        public static readonly DbValueSpec<bool> StepSucceeded = new("p_succeeded", DbKind.Boolean);

        /// <summary>
        /// The job's reset count an ordinary step's body began under: <c>record_job_step</c> stores that step's one
        /// write only while the count still stands.
        /// </summary>
        public static readonly DbValueSpec<long> StepResetCount = new("p_reset_count", DbKind.Int64);

        /// <summary>The next run a slot's final status lands with: the pause instant when its handler paused it, which marks it held.</summary>
        public static readonly DbValueSpec<DateTime?> JobNextRunAtUtc = new("p_job_next_run_at_utc", DbKind.UtcInstant);

        /// <summary>
        /// sys.alerts projection cursor, id part: the events.id consumed last on the prior tick. It only
        /// breaks the tie among rows sharing the cursor's instant and execution number.
        /// </summary>
        public static readonly DbValueSpec<long> CursorEventId = new("p_cursor_event_id", DbKind.Int64);

        /// <summary>
        /// sys.alerts projection cursor, execution part: the execution number of the event consumed last, or 0 with
        /// the horizon an empty read advanced to. Within one instant it orders a job's attempts as they ran.
        /// </summary>
        public static readonly DbValueSpec<long> CursorExecutionNumber = new("p_cursor_execution_number", DbKind.Int64);

        /// <summary>
        /// sys.alerts projection cursor, instant part: the created_at_utc of the last event consumed, or
        /// the horizon an empty read advanced to. The read takes rows stamped after it, or stamped the same
        /// at a later execution number or id, so an id that inverted against its stamp is never stepped over.
        /// </summary>
        public static readonly DbValueSpec<DateTime> AlertCursorUtc = new("p_cursor_utc", DbKind.UtcInstant);

        /// <summary>
        /// sys.alerts projection source: the execution number of the events row being projected into an alert. Null
        /// for a manual raise, which has no event behind it. The raise and auto-resolve compare it against the
        /// alert's stored last_projected_execution_number so a replayed event changes nothing.
        /// </summary>
        public static readonly DbValueSpec<long?> SourceExecutionNumber = new("p_source_execution_number", DbKind.Int64);

        /// <summary>
        /// sys.alerts safe horizon: the instant the projection read stops at, computed once per pass
        /// from the database clock less the command-timeout lag (<see cref="AlertsOperations.SafeHorizonLag"/>)
        /// and handed to every read of that pass, so an event whose id was allocated before a still-open
        /// transaction's is never stepped over, and no two reads of one pass can disagree on the boundary.
        /// </summary>
        public static readonly DbValueSpec<DateTime> AlertHorizonUtc = new("p_horizon_utc", DbKind.UtcInstant);

        /// <summary>
        /// sys.alerts batch cap: max rows the projection / delivery read returns per tick.
        /// </summary>
        public static readonly DbValueSpec<int> AlertBatchSize = new("p_alert_batch_size", DbKind.Int32);

        /// <summary>
        /// sys.alerts delivery read, where a page starts: the created_at_utc and id of the last alert the page before it
        /// returned. The first page passes the Unix epoch and zero, which lie before every alert.
        /// </summary>
        public static readonly DbValueSpec<DateTime> AlertAfterCreatedAtUtc = new("p_after_created_at_utc", DbKind.UtcInstant);

        /// <inheritdoc cref="AlertAfterCreatedAtUtc"/>
        public static readonly DbValueSpec<long> AlertAfterId = new("p_after_alert_id", DbKind.Int64);

        /// <summary>
        /// lineage-map direct-children cap: the read fetches ChildLimit + 1 so the caller can flag a truncated set.
        /// </summary>
        public static readonly DbValueSpec<int> ChildFetchLimit = new("p_child_limit", DbKind.Int32);

        /// <summary>Steps a capped read fetches: its limit plus one, so the tail row says more exist.</summary>
        public static readonly DbValueSpec<int> StepFetchLimit = new("p_step_limit", DbKind.Int32);

        /// <summary>Ancestors the lineage read walks: its limit plus one, so the tail row says more exist.</summary>
        public static readonly DbValueSpec<int> AncestorFetchLimit = new("p_ancestor_limit", DbKind.Int32);

        /// <summary>Executions a definition's performance read counts, newest first.</summary>
        public static readonly DbValueSpec<int> ExecutionFetchLimit = new("p_execution_limit", DbKind.Int32);

        /// <summary>The length of the intervals a definition's performance read cuts its range into.</summary>
        public static readonly DbValueSpec<int> IntervalSeconds = new("p_interval_seconds", DbKind.Int32);

        /// <summary>The instant a retention delete judges its rows against.</summary>
        public static readonly DbValueSpec<DateTime> PurgeCutoffUtc = new("p_cutoff_utc", DbKind.UtcInstant);

        /// <summary>The most rows one batch of a retention delete takes.</summary>
        public static readonly DbValueSpec<int> PurgeBatchSize = new("p_batch_size", DbKind.Int32);

        /// <summary>
        /// The retention-date half of the jobs walk's cursor (<see cref="RetentionCursor"/>); a walk starts at
        /// <see cref="DateTime.MinValue"/>.
        /// </summary>
        public static readonly DbValueSpec<DateTime> PurgeAfterRetentionUtc = new("p_after_retention_utc", DbKind.UtcInstant);

        /// <summary>The job id half of the jobs walk's cursor; see <see cref="PurgeAfterRetentionUtc"/>.</summary>
        public static readonly DbValueSpec<long> PurgeAfterJobId = new("p_after_job_id", DbKind.Int64);

        /// <summary>The instant half of the event position a batch of an events pass reads on from.</summary>
        public static readonly DbValueSpec<DateTime> PurgeAfterCreatedUtc = new("p_after_created_utc", DbKind.UtcInstant);

        /// <summary>The event id half of the event position; see <see cref="PurgeAfterCreatedUtc"/>.</summary>
        public static readonly DbValueSpec<long> PurgeAfterEventId = new("p_after_event_id", DbKind.Int64);

        /// <summary>JSON array of <c>{"job_id":...}</c> objects protected by undispositioned alert skips, or null.</summary>
        public static readonly DbValueSpec<string?> PurgeProtectedJobIds = new("p_protected_job_ids", DbKind.UnicodeString, -1);

        /// <summary>
        /// List-read paging: rows requested per page plus one row to detect HasMore.
        /// </summary>
        public static readonly DbValueSpec<int> PageTake = new("p_take", DbKind.Int32);

        /// <summary>The instant a pass decides at, read from the database clock before the read it binds to.</summary>
        public static readonly DbValueSpec<DateTime> NowUtc = new("p_now_utc", DbKind.UtcInstant);

        /// <summary>A manual firing's envelope, the ASCII JSON of a <c>FiringEnvelope</c> with no contributors.</summary>
        public static readonly DbValueSpec<string> FiringEnvelope = new("p_envelope", DbKind.UnicodeString, 512);

        /// <summary>Fresh public ref for a permanent slot job created on demand by a dynamic schedule upsert.</summary>
        public static readonly DbValueSpec<Guid> SlotJobRef = new("p_slot_job_ref", DbKind.Guid);

        /// <summary>Existing dynamic schedule id when <c>UpsertSchedule</c> updates in place; null on insert.</summary>
        public static readonly DbValueSpec<int?> ExistingScheduleId = new("p_existing_schedule_id", DbKind.Int32);

        /// <summary>Whether <c>UpsertSchedule</c> changed timing and must retime <c>schedules_state</c>.</summary>
        public static readonly DbValueSpec<bool> RetimeSchedule = new("p_retime", DbKind.Boolean);

        /// <summary>Whether <c>UpsertSchedule</c> changed capacity/expiry on a parked active schedule and must wake it.</summary>
        public static readonly DbValueSpec<bool> WakeParkedSchedule = new("p_wake_parked", DbKind.Boolean);

        /// <summary>JSON details payload for the <c>schedule.retimed</c> event emitted alongside a retiming upsert.</summary>
        public static readonly DbValueSpec<byte[]?> RetimedDetails = new("p_retimed_details", DbKind.BinaryPayload);

        /// <summary>Window ahead of the database clock for the due-soon schedule count.</summary>
        public static readonly DbValueSpec<int> DueSoonSeconds = new("p_due_soon_seconds", DbKind.Int32);

        public static readonly DbValueSpec<string?> JobNameFilter = new("p_job_name", DbKind.AsciiString, 128);

        /// <summary>
        /// List-read lane filter: non-null restricts to jobs in lanes of this name. Sized to lanes.lane_name
        /// (128) and bound canonical, as the name is stored.
        /// </summary>
        public static readonly DbValueSpec<string?> LaneFilter = new("p_lane_filter", DbKind.AsciiString, 128);

        /// <summary>
        /// List-read tag filters encoded as JSON rows with canonical tag_name and internal tag_value_search.
        /// NULL means no tag filter. The operation SQL parses this provider-locally.
        /// </summary>
        public static readonly DbValueSpec<string?> TagFiltersJson = new("p_tag_filters", DbKind.UnicodeString, -1);

        public static readonly DbValueSpec<long?> TagTargetLookupId = new("p_lookup_id", DbKind.Int64);

        public static readonly DbValueSpec<string?> TagTargetLookupName = new("p_lookup_name", DbKind.AsciiString, 128);

        public static readonly DbValueSpec<string> TagItemsJson = new("p_items_json", DbKind.UnicodeString, -1);

        /// <summary>
        /// List-read keyset cursors: the last returned row's order-key values; all NULL on page one.
        /// </summary>
        public static readonly DbValueSpec<DateTime?> CursorCreatedAtUtc = new("p_cursor_created_at_utc", DbKind.UtcInstant);

        public static readonly DbValueSpec<DateTime?> CursorNextOccurrenceAtUtc = new("p_cursor_next_occurrence_at_utc", DbKind.UtcInstant);

        public static readonly DbValueSpec<DateTime?> CursorLastSeenAtUtc = new("p_cursor_last_seen_at_utc", DbKind.UtcInstant);

        /// <summary>
        /// A range of event created instants: inclusive lower bound / exclusive upper bound. ListEvents binds NULL to leave a bound open.
        /// </summary>
        public static readonly DbValueSpec<DateTime?> EventCreatedFromUtc = new("p_created_from_utc", DbKind.UtcInstant);

        public static readonly DbValueSpec<DateTime?> EventCreatedToUtc = new("p_created_to_utc", DbKind.UtcInstant);

        public static readonly DbValueSpec<long?> CursorId = new("p_cursor_id", DbKind.Int64);

        public static readonly DbValueSpec<int?> CursorIntId = new("p_cursor_int_id", DbKind.Int32);

        public static readonly DbValueSpec<string?> CursorNamespaceName = new("p_cursor_namespace_name", DbKind.AsciiString, 128);

        public static readonly DbValueSpec<string?> CursorTenantName = new("p_cursor_tenant_name", DbKind.AsciiString, 128);

        public static readonly DbValueSpec<string?> CursorSequenceName = new("p_cursor_sequence_name", DbKind.AsciiString, 64);

        public static readonly DbValueSpec<string?> CursorJobName = new("p_cursor_job_name", DbKind.AsciiString, 128);

        public static readonly DbValueSpec<string?> CursorCalendarName = new("p_cursor_calendar_name", DbKind.AsciiString, 128);

        public static readonly DbValueSpec<int?> CursorCheckpointKind = new("p_cursor_kind", DbKind.Int32);

        public static readonly DbValueSpec<string?> CursorCheckpointName = new("p_cursor_checkpoint_name", DbKind.AsciiString, 128);

        public static readonly DbValueSpec<string?> CursorTagName = new("p_cursor_tag_name", DbKind.AsciiString, 128);

        public static readonly DbValueSpec<string?> CursorStepName = new("p_cursor_step_name", DbKind.AsciiString, 128);

        public static readonly DbValueSpec<int?> CursorVersion = new("p_cursor_version", DbKind.Int32);

        public static readonly DbValueSpec<string?> CursorScheduleName = new("p_cursor_schedule_name", DbKind.AsciiString, 128);

        public static readonly DbValueSpec<int?> CursorBinding = new("p_cursor_binding", DbKind.Int32);

        /// <summary>
        /// List-read tri-state flags: true applies the restriction, NULL skips it.
        /// </summary>
        public static readonly DbValueSpec<bool?> LiveOnlyFlag = new("p_live_only", DbKind.Boolean);

        public static readonly DbValueSpec<bool?> UnresolvedOnlyFlag = new("p_unresolved_only", DbKind.Boolean);

        /// <summary>
        /// List-read tri-state flag: null skips the filter, true/false restrict to acknowledged/unacknowledged
        /// rows (unlike the "only" flags above, both non-null states are meaningful, not just true).
        /// </summary>
        public static readonly DbValueSpec<bool?> AcknowledgedFilter = new("p_acknowledged", DbKind.Boolean);

        /// <summary>
        /// ListJobs tri-state flag: null skips the filter, true/false restrict to terminal/non-terminal rows.
        /// </summary>
        public static readonly DbValueSpec<bool?> FinishedFilter = new("p_finished", DbKind.Boolean);

        /// <summary>
        /// List-read total toggle: when requested, storage computes the filter-wide row count into the
        /// second result set. Skipping the total keeps a page read from paying that cost.
        /// </summary>
        public static readonly DbValueSpec<bool?> IncludeTotalFlag = new("p_include_total", DbKind.Boolean);

        /// <summary>Event-list toggle: non-null widens the job filter to the job and its direct children; NULL is the job alone.</summary>
        public static readonly DbValueSpec<bool?> IncludeChildrenFlag = new("p_include_children", DbKind.Boolean);

        /// <summary>
        /// List-read name search: non-null restricts to rows whose name LIKE the bound pattern (the
        /// caller wraps the term in '%' on both sides, so this is a contains match, matching how the
        /// tenant list searches); NULL matches all. Names are kebab and the filter validators reject
        /// '%' and '_', so a caller cannot smuggle LIKE wildcards through the term.
        /// </summary>
        public static readonly DbValueSpec<string?> NameSearchFilter = new("p_name_search", DbKind.AsciiString, 256);

        /// <summary>The start of a sequence's name, compared as text and never as a pattern; NULL matches all.</summary>
        public static readonly DbValueSpec<string?> SequenceNamePrefix = new("p_name_prefix", DbKind.AsciiString, 64);

        /// <summary>
        /// Tenant list free-text search: non-null is a pre-lowercased '%term%' LIKE pattern matched
        /// (case-insensitively, via LOWER() on the columns) against tenant_name / display_name /
        /// description; NULL matches all. Unicode so it can carry display_name / description text.
        /// </summary>
        public static readonly DbValueSpec<string?> TenantSearch = new("p_search", DbKind.UnicodeString, 512);

        /// <summary>
        /// Optional CAS guard for the job control verbs:
        /// null skips the version check (last write wins); non-null requires an existing row at exactly
        /// that version, else the write is rejected with VersionConflict (or NotFound when no row exists
        /// at the scope).
        /// </summary>
        public static readonly DbValueSpec<long?> ExpectedRowVersionOptional = new("p_expected_version", DbKind.Int64);

        /// <summary>
        /// Admin metadata CAS guard: the caller's expected row version; a mismatch rejects with the row's current version.
        /// </summary>
        public static readonly DbValueSpec<long> ExpectedRowVersion = new("p_expected_version", DbKind.Int64);

        /// <summary>SaveCalendarDraft's guard: the family's latest version the caller saw, 0 for a family with none yet.</summary>
        public static readonly DbValueSpec<int> ExpectedLatestVersion = new("p_expected_latest_version", DbKind.Int32);

        /// <summary>SaveCalendarDraft's name lock on PostgreSQL: the calendar name's <see cref="AdvisoryLockKey"/> number.</summary>
        public static readonly DbValueSpec<int> CalendarLockKey = new("p_calendar_lock_key", DbKind.Int32);

        /// <summary>The reclaim's schedule lock on PostgreSQL: the schedules key's <see cref="AdvisoryLockKey"/> number.</summary>
        public static readonly DbValueSpec<int> ScheduleLockKey = new("p_schedule_lock_key", DbKind.Int32);

        /// <summary>The most stuck jobs one reclaim call takes: <see cref="ReclaimStuckJobsCommand.BatchSize"/>.</summary>
        public static readonly DbValueSpec<int> ReclaimBatchSize = new("p_batch_size", DbKind.Int32);

        /// <summary>The reclaim's cursor, the worker of the row its batch reads on past: <see cref="ReclaimCursor"/>.</summary>
        public static readonly DbValueSpec<int> ReclaimAfterWorkerId = new("p_after_worker_id", DbKind.Int32);

        /// <summary>The reclaim's cursor, the job of the row its batch reads on past.</summary>
        public static readonly DbValueSpec<long> ReclaimAfterJobId = new("p_after_job_id", DbKind.Int64);

        /// <summary>ArchiveCalendar's and PublishCalendar's guard: the family's current, published version the caller saw.</summary>
        public static readonly DbValueSpec<int> ExpectedCurrentVersion = new("p_expected_current_version", DbKind.Int32);

        /// <summary>PublishCalendar's candidate: the draft version that becomes current.</summary>
        public static readonly DbValueSpec<int> CandidateVersion = new("p_candidate_version", DbKind.Int32);

        /// <summary>
        /// ParkOutboxSignal supersede guard: a pending command whose park instant is at or before
        /// this cutoff (now minus WorkerDeadAfter) has had no live consumer for the whole dead window,
        /// so a new command may overwrite it; anything younger rejects instead.
        /// </summary>
        public static readonly DbValueSpec<DateTime> StaleBefore = new("p_stale_before_utc", DbKind.UtcInstant);

        /// <summary>
        /// ParkOutboxSignal's compare-and-swap: the pending command a stale park may replace, as the park read it, or
        /// null when none may (a planned command, or none pending).
        /// </summary>
        public static readonly DbValueSpec<byte[]?> ReplaceableValue = new("p_replaceable_value", DbKind.BinaryPayload);

        /// <summary>PlanOutboxSignal's replacement value: the command it read, carrying the rows it targets.</summary>
        public static readonly DbValueSpec<byte[]> PlannedValue = new("p_planned_value", DbKind.BinaryPayload);

        /// <summary>The most parked jobs one pass of a retire cancels.</summary>
        public static readonly DbValueSpec<int> RetirePassSize = new("p_pass_size", DbKind.Int32);

        /// <summary>The job id a pass of a retire reads the definition's parked jobs on from; a drain starts at 0.</summary>
        public static readonly DbValueSpec<long> RetirePassAfterJobId = new("p_after_job_id", DbKind.Int64);

        /// <summary>
        /// A JSON array of <c>{"event_id", "job_id"}</c> objects naming every unresolved skip for the replay read.
        /// </summary>
        public static readonly DbValueSpec<string?> AlertPoisonEvents = new("p_alert_poison_events", DbKind.UnicodeString, -1);
    }
}
