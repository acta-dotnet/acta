/* The retire's first transaction: the definition, its permanent job and its schedules. Its parked jobs are
   cancelled after it, in passes (CancelDefinitionJobs). */
/* One batch, one transaction; only the final SELECT selects a column. */
/* The namespace's schedule lock, exclusive, before any row lock (docs/sql-internals.md, "Schedule lock"). */
SELECT
FROM {{schema}}.definitions jd, pg_advisory_xact_lock({{schedules_lock_key}}, jd.namespace_id) AS retire_definition_lock
WHERE jd.definition_id = @p_definition_id;

WITH target AS (
    SELECT jd.definition_id, jd.namespace_id, jd.definition_status_code, jd.version
    FROM {{schema}}.definitions jd
    WHERE jd.definition_id = @p_definition_id
    FOR UPDATE
),
retired AS (
    UPDATE {{schema}}.definitions jd
    SET
        definition_status_code = 240 /* DefinitionStatus.Retired */,
        -- The definitions stamp, taken under the schedule lock and past the namespace's newest (docs/sql-internals.md,
        -- "Schedule lock").
        modified_at_utc = GREATEST(statement_timestamp(), (SELECT MAX(d.modified_at_utc) FROM {{schema}}.definitions d WHERE d.namespace_id = t.namespace_id) + interval '1 microsecond'),
        version = jd.version + 1
    FROM target t
    WHERE
        jd.definition_id = t.definition_id
        AND t.version = @p_version
        AND t.definition_status_code <> 240 /* DefinitionStatus.Retired */
    RETURNING jd.definition_id, jd.namespace_id, jd.version
),
-- A permanent slot is left inert, not cancelled, so a build that registers the definition again finds it ready
-- to fire: a queued firing settles below and the slot returns to Idle, a paused one keeps its hold, and one an
-- attempt still runs lands as it would.
slots AS (
    SELECT r.job_id, r.job_status_code
    FROM {{schema}}.jobs j
    INNER JOIN {{schema}}.jobs_state r ON r.job_id = j.job_id
    WHERE
        j.definition_id IN (SELECT d.definition_id FROM retired d)
        AND j.job_kind_code = 20 /* JobKind.Permanent */
        AND r.job_status_code IN (
            10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */, 30 /* JobStatus.Paused */
        )
    FOR UPDATE OF r
),
idled AS (
    UPDATE {{schema}}.jobs_state r
    SET
        job_status_code = 40 /* JobStatus.Idle */,
        next_run_at_utc = NULL,
        modified_at_utc = now(),
        version = r.version + 1
    FROM slots sl
    WHERE r.job_id = sl.job_id AND sl.job_status_code <> 30 /* JobStatus.Paused */
    RETURNING 1
),
-- The slot's outstanding firing settles with the retire. A slot holds no schedule's capacity, so no count moves.
settled AS (
    UPDATE {{schema}}.checkpoints cp
    SET
        checkpoint_status_code = 220 /* CheckpointStatus.Cancelled */,
        execution_number = NULL,
        modified_at_utc = now(),
        version = cp.version + 1
    FROM slots sl
    WHERE
        cp.job_id = sl.job_id
        AND cp.checkpoint_kind_code = 60 /* CheckpointKind.Firing */
        AND cp.checkpoint_name = 'sys.firing'
        AND cp.checkpoint_status_code = 10 /* CheckpointStatus.Pending */
    RETURNING 1
),
cleared AS (
    UPDATE {{schema}}.schedules_state st
    SET
        next_occurrence_at_utc = NULL,

        next_evaluation_at_utc = NULL,

        evaluation_status_code = 30 /* ScheduleEvaluationStatus.Exhausted */,

        version = st.version + 1,
        modified_at_utc = now()
    FROM {{schema}}.schedules s
    INNER JOIN retired d ON d.definition_id = s.definition_id
    WHERE
        st.schedule_id = s.schedule_id
    RETURNING 1
),
-- The schedules lose their timing fingerprint, so a build that registers the definition again retimes them from
-- now, as it would a changed declaration.
unfingerprinted AS (
    UPDATE {{schema}}.schedules s
    SET
        timing_fingerprint = 'retired',
        modified_at_utc = now(),
        version = s.version + 1
    FROM retired d
    WHERE s.definition_id = d.definition_id
    RETURNING 1
),
definition_event AS (
    INSERT INTO {{schema}}.events (
        event_code,
        created_at_utc,
        namespace_id,
        entity_code,
        entity_id,
        definition_id,
        event_message,
        actor,
        details_format_id,
        details)
    SELECT
        7 /* EventCode.DefinitionRetired */,
        now(),
        d.namespace_id,
        3 /* EntityKind.Definition */,
        d.definition_id,
        d.definition_id,
        @p_event_message,
        @p_actor,
        @p_details_format_id,
        @p_details
    FROM retired d
    RETURNING 1
)
SELECT
    CASE
        WHEN t.definition_id IS NULL THEN 2 /* DefinitionOverrideAction.NotFound */
        WHEN t.version <> @p_version THEN 3 /* DefinitionOverrideAction.VersionConflict */
        ELSE 1 /* DefinitionOverrideAction.Applied */
    END::SMALLINT AS action,
    COALESCE(d.version, t.version) AS version,
    t.namespace_id AS namespace_id
FROM (SELECT 1 AS probe) q
LEFT JOIN target t ON TRUE
LEFT JOIN retired d ON TRUE;
