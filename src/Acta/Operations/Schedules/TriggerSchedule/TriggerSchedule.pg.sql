/* The namespace's schedule lock, shared, before any row lock (docs/sql-internals.md, "Schedule lock"), then the
   slot's jobs_state row, then its schedules row, the order an admission takes them in: a manual firing is an
   admission with no contributors. */
/* One batch, one transaction; only the final SELECT selects a column. */
SELECT
FROM {{schema}}.jobs j, pg_advisory_xact_lock_shared({{schedules_lock_key}}, j.namespace_id) AS trigger_schedule_lock
WHERE j.job_id = @p_job_id;

SELECT
FROM (
    SELECT r.job_id
    FROM {{schema}}.jobs_state r
    WHERE r.job_id = @p_job_id
    FOR UPDATE
) trigger_schedule_lock;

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
) trigger_schedule_lock;

/* The firing is read in a statement after the slot's lock, so it reads as the row's holder committed it. */
/* Only an Idle slot takes a manual firing: a busy one is Rejected rather than queued behind, and a held,
   cancelled, or finished one needs its operator verb first. A paused schedule is Rejected too, and so is a
   suspended namespace. */
/* The namespace is read here after the lock a suspension holds exclusive. */
SELECT
FROM set_config('acta.trigger_schedule_decision', (
    SELECT json_agg(x)::text
    FROM (
        SELECT
            CASE
                WHEN t.schedule_id IS NULL THEN 2 /* ControlAction.NotFound */
                WHEN t.schedule_status_code = 30 /* ScheduleStatus.Paused */ THEN 3 /* ControlAction.Rejected */
                WHEN NOT EXISTS (
                    SELECT 1
                    FROM {{schema}}.namespaces n
                    INNER JOIN {{schema}}.jobs j ON j.namespace_id = n.namespace_id
                    WHERE j.job_id = @p_job_id AND n.namespace_status_code = 10 /* NamespaceStatus.Active */
                )
                    THEN 3 /* ControlAction.Rejected */
                WHEN r.job_status_code = 40 /* JobStatus.Idle */
                    AND cp.checkpoint_status_code IS DISTINCT FROM 10 /* CheckpointStatus.Pending */
                    THEN 1 /* ControlAction.Applied */
                ELSE 3 /* ControlAction.Rejected */
            END AS action,
            r.execution_number
        FROM (SELECT 1) one
        LEFT JOIN (
            SELECT js.schedule_id, js.schedule_status_code
            FROM {{schema}}.schedules js
            INNER JOIN {{schema}}.definitions d ON d.definition_id = js.definition_id
            WHERE
                js.schedule_id = @p_schedule_id
                AND js.schedule_status_code <> 240 /* ScheduleStatus.Orphaned */
                AND d.definition_status_code <> 240 /* DefinitionStatus.Retired */
        ) t ON true
        LEFT JOIN {{schema}}.jobs_state r ON r.job_id = @p_job_id
        LEFT JOIN {{schema}}.checkpoints cp
            ON cp.job_id = r.job_id AND cp.checkpoint_kind_code = 60 /* CheckpointKind.Firing */ AND cp.checkpoint_name = 'sys.firing'
    ) x
), true);

UPDATE {{schema}}.jobs_state AS r
SET
    next_run_at_utc = now(),
    job_status_code = 10 /* JobStatus.Ready */,
    failure_count = 0,
    modified_at_utc = now(),
    version = r.version + 1
FROM json_to_recordset(current_setting('acta.trigger_schedule_decision')::json) AS s (action SMALLINT)
WHERE r.job_id = @p_job_id AND s.action = 1 /* ControlAction.Applied */;

INSERT INTO {{schema}}.checkpoints (
    job_id, checkpoint_kind_code, checkpoint_name, checkpoint_status_code,
    value_format_id, value, execution_number, created_at_utc, modified_at_utc, version)
SELECT
    @p_job_id, 60 /* CheckpointKind.Firing */, 'sys.firing', 10 /* CheckpointStatus.Pending */,
    1 /* JobPayloadFormat.Json */, convert_to(@p_envelope, 'UTF8'), NULL, now(), now(), 0
FROM json_to_recordset(current_setting('acta.trigger_schedule_decision')::json) AS s (action SMALLINT)
WHERE s.action = 1 /* ControlAction.Applied */
ON CONFLICT (job_id, checkpoint_kind_code, checkpoint_name) DO UPDATE SET
    checkpoint_status_code = EXCLUDED.checkpoint_status_code,
    value_format_id = EXCLUDED.value_format_id,
    value = EXCLUDED.value,
    execution_number = NULL,
    modified_at_utc = now(),
    version = {{schema}}.checkpoints.version + 1;

INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id,
    entity_code, entity_id,
    definition_id, lineage_root_job_id,
    execution_number,
    event_message, actor, details_format_id, details
)
SELECT
    42 /* EventCode.ScheduleTriggered */, now(), j.namespace_id,
    4 /* EntityKind.Job */, j.job_id,
    j.definition_id, COALESCE(j.lineage_root_job_id, j.job_id),
    s.execution_number,
    @p_event_message, @p_actor, @p_details_format_id, @p_details
FROM {{schema}}.jobs j
CROSS JOIN json_to_recordset(current_setting('acta.trigger_schedule_decision')::json) AS s (action SMALLINT, execution_number BIGINT)
WHERE
    j.job_id = @p_job_id
    AND s.action = 1 /* ControlAction.Applied */;

SELECT
    s.action AS action,
    js.schedule_status_code AS status,
    js.paused_until_utc,
    st.next_occurrence_at_utc,
    js.version AS version,
    CASE WHEN s.action = 1 /* ControlAction.Applied */ THEN sj.job_ref END AS job_ref
FROM json_to_recordset(current_setting('acta.trigger_schedule_decision')::json) AS s (action SMALLINT)
LEFT JOIN {{schema}}.schedules js ON js.schedule_id = @p_schedule_id AND s.action <> 2 /* ControlAction.NotFound */
LEFT JOIN {{schema}}.schedules_state st ON st.schedule_id = js.schedule_id
LEFT JOIN {{schema}}.jobs sj ON sj.job_id = js.job_id;
