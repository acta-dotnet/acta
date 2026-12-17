/* The namespace's schedule lock, shared, before any row lock (docs/sql-internals.md, "Schedule lock"), so the
   reads below see a retire or registration that committed. */
/* One batch, one transaction; only the final SELECT selects a column. */
SELECT
FROM {{schema}}.schedules js, pg_advisory_xact_lock_shared({{schedules_lock_key}}, js.namespace_id) AS resume_schedule_lock
WHERE js.schedule_id = @p_schedule_id;

/* Lock order: the slot's jobs_state row, then schedules_state, then schedules (docs/sql-internals.md, "Schedule
   lock"). */
/* The slot's row is written back as locked (same doc, "A read after a lock"). */
WITH resume_schedule_lock AS (
    SELECT r.job_id
    FROM {{schema}}.jobs_state r
    WHERE r.job_id = (SELECT js.job_id FROM {{schema}}.schedules js WHERE js.schedule_id = @p_schedule_id)
    FOR UPDATE
)
UPDATE {{schema}}.jobs_state r
SET failure_count = r.failure_count
FROM resume_schedule_lock k
WHERE r.job_id = k.job_id;

SELECT
FROM (
    SELECT st.schedule_id
    FROM {{schema}}.schedules_state st
    WHERE st.schedule_id = @p_schedule_id
    FOR UPDATE OF st
) resume_schedule_lock;

SELECT
FROM (
    SELECT js.schedule_id
    FROM {{schema}}.schedules js
    INNER JOIN {{schema}}.definitions d ON d.definition_id = js.definition_id
    WHERE
        js.schedule_id = @p_schedule_id
        AND js.schedule_status_code <> 240 /* ScheduleStatus.Orphaned */
        AND d.definition_status_code <> 240 /* DefinitionStatus.Retired */
    FOR UPDATE OF js
) resume_schedule_lock;

/* A resume of a schedule that is not paused changes nothing and records nothing. */
/* Its only write is the locked slot's write-back. */
SELECT
FROM set_config('acta.resume_schedule_action', COALESCE((
    SELECT
        CASE
            WHEN js.schedule_status_code <> 30 /* ScheduleStatus.Paused */ THEN 6 /* ControlAction.AlreadyInState */
            ELSE 1 /* ControlAction.Applied */
        END
    FROM {{schema}}.schedules js
    INNER JOIN {{schema}}.definitions d ON d.definition_id = js.definition_id
    WHERE
        js.schedule_id = @p_schedule_id
        AND js.schedule_status_code <> 240 /* ScheduleStatus.Orphaned */
        AND d.definition_status_code <> 240 /* DefinitionStatus.Retired */
), 2 /* ControlAction.NotFound */)::TEXT, true);

UPDATE {{schema}}.schedules_state
SET
    -- The remembered cursor stays; the admitter applies the misfire policy to it at its next pass.
    next_evaluation_at_utc = now(),
    evaluation_status_code = 60 /* ScheduleEvaluationStatus.Resumed */,
    version = version + 1,
    modified_at_utc = now()
WHERE
    schedule_id = @p_schedule_id
    AND current_setting('acta.resume_schedule_action')::SMALLINT = 1 /* ControlAction.Applied */;

UPDATE {{schema}}.schedules
SET
    schedule_status_code = 10 /* ScheduleStatus.Active */,
    paused_until_utc = NULL,
    pause_message = NULL,
    modified_at_utc = now(),
    version = version + 1
WHERE
    schedule_id = @p_schedule_id
    AND current_setting('acta.resume_schedule_action')::SMALLINT = 1 /* ControlAction.Applied */;

-- Recorded against the slot, or against the definition when the schedule has none.
INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id,
    entity_code, entity_id,
    definition_id, tenant_id, lineage_root_job_id,
    execution_number,
    event_message, actor, details_format_id, details
)
SELECT
    39 /* EventCode.ScheduleResumed */, now(), js.namespace_id,
    CASE WHEN js.job_id IS NULL THEN 3 /* EntityKind.Definition */ ELSE 4 /* EntityKind.Job */ END,
    COALESCE(js.job_id, js.definition_id),
    js.definition_id, COALESCE(j.tenant_id, js.tenant_id), COALESCE(j.lineage_root_job_id, j.job_id),
    r.execution_number,
    @p_event_message, @p_actor, @p_details_format_id, @p_details
FROM {{schema}}.schedules js
LEFT JOIN {{schema}}.jobs j ON j.job_id = js.job_id
LEFT JOIN {{schema}}.jobs_state r ON r.job_id = js.job_id
WHERE
    js.schedule_id = @p_schedule_id
    AND current_setting('acta.resume_schedule_action')::SMALLINT = 1 /* ControlAction.Applied */;

SELECT
    current_setting('acta.resume_schedule_action')::SMALLINT AS action,
    js.schedule_status_code AS status,
    js.paused_until_utc,
    st.next_occurrence_at_utc,
    js.version AS version
FROM (SELECT 1) one
LEFT JOIN {{schema}}.schedules js
    ON js.schedule_id = @p_schedule_id AND current_setting('acta.resume_schedule_action')::SMALLINT <> 2 /* ControlAction.NotFound */
LEFT JOIN {{schema}}.schedules_state st ON st.schedule_id = js.schedule_id;
