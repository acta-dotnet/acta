DROP TABLE IF EXISTS temp._rs_target;

-- A resume of a schedule that is not paused writes nothing.
CREATE TEMP TABLE _rs_target AS
SELECT
    js.schedule_id,
    js.schedule_status_code <> 30 /* ScheduleStatusCode.Paused */ AS unchanged
FROM {{schema}}.schedules js
INNER JOIN {{schema}}.definitions d ON d.definition_id = js.definition_id
WHERE
    js.schedule_id = @p_schedule_id
    AND js.schedule_status_code <> 240 /* ScheduleStatusCode.Orphaned */
    AND d.definition_status_code <> 240 /* DefinitionStatusCode.Retired */;

-- Recorded against the slot, or against the definition when the schedule has none.
INSERT INTO {{schema}}.events (
    event_code,
    created_at_utc,
    namespace_id,
    entity_code,
    entity_id,
    definition_id,
    tenant_id,
    lineage_root_job_id,
    execution_number,
    event_message,
    actor,
    details_format_id,
    details)
SELECT
    39 /* EventCode.ScheduleResumed */,
    {{now}},
    js.namespace_id,
    CASE WHEN js.job_id IS NULL THEN 3 /* EntityCode.Definition */ ELSE 4 /* EntityCode.Job */ END,
    COALESCE(js.job_id, js.definition_id),
    js.definition_id,
    COALESCE(j.tenant_id, js.tenant_id),
    COALESCE(j.lineage_root_job_id, j.job_id),
    r.execution_number,
    @p_event_message,
    @p_actor,
    @p_details_format_id,
    @p_details
FROM temp._rs_target t
JOIN {{schema}}.schedules js ON js.schedule_id = t.schedule_id
LEFT JOIN {{schema}}.jobs j ON j.job_id = js.job_id
LEFT JOIN {{schema}}.jobs_state r ON r.job_id = js.job_id
WHERE t.unchanged = 0;

UPDATE {{schema}}.schedules
SET
    schedule_status_code = 10 /* ScheduleStatusCode.Active */,
    paused_until_utc = NULL,
    pause_message = NULL,
    modified_at_utc = {{now}},
    version = version + 1
WHERE schedule_id IN (SELECT t.schedule_id FROM temp._rs_target t WHERE t.unchanged = 0);

UPDATE {{schema}}.schedules_state
SET
    -- The remembered cursor stays; the admitter applies the misfire policy to it at its next pass.
    next_evaluation_at_utc = {{now}},
    evaluation_status_code = 60 /* ScheduleEvaluationStatusCode.Resumed */,
    version = version + 1,
    modified_at_utc = {{now}}
WHERE schedule_id IN (SELECT t.schedule_id FROM temp._rs_target t WHERE t.unchanged = 0);


SELECT
    CASE
        WHEN t.schedule_id IS NULL THEN 2 /* ControlAction.NotFound */
        WHEN t.unchanged = 1 THEN 6 /* ControlAction.AlreadyInState */
        ELSE 1 /* ControlAction.Applied */
    END AS action,
    js.schedule_status_code AS status,
    js.paused_until_utc,
    st.next_occurrence_at_utc,
    js.version AS version
FROM (SELECT @p_schedule_id AS qid) q
LEFT JOIN temp._rs_target t ON 1 = 1
LEFT JOIN {{schema}}.schedules js ON js.schedule_id = t.schedule_id
LEFT JOIN {{schema}}.schedules_state st ON st.schedule_id = js.schedule_id;
