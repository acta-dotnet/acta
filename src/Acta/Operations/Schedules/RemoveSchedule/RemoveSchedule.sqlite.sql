DROP TABLE IF EXISTS temp._rs_target;

CREATE TEMP TABLE _rs_target AS
SELECT
    CASE
        WHEN js.schedule_id IS NULL THEN 2 /* ControlAction.NotFound */
        WHEN js.schedule_origin_code <> 20 /* ScheduleOriginCode.Dynamic */ THEN 3 /* ControlAction.Rejected */
        ELSE 1 /* ControlAction.Applied */
    END AS action,
    js.schedule_id,
    js.namespace_id,
    js.job_id,
    js.definition_id,
    js.tenant_id,
    js.version
FROM (SELECT 1) one
LEFT JOIN {{schema}}.namespaces n ON n.namespace_name = @p_namespace_name
LEFT JOIN {{schema}}.definitions d ON d.namespace_id = n.namespace_id AND d.definition_name = @p_job_name
LEFT JOIN {{schema}}.schedules js ON js.definition_id = d.definition_id AND js.schedule_name = @p_schedule_name;

INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id,
    entity_code, entity_id,
    definition_id, tenant_id, lineage_root_job_id,
    execution_number,
    event_message, actor, details_format_id, details
)
SELECT
    50 /* EventCode.ScheduleRemoved */, {{now}}, t.namespace_id,
    CASE WHEN t.job_id IS NULL THEN 3 /* EntityCode.Definition */ ELSE 4 /* EntityCode.Job */ END,
    COALESCE(t.job_id, t.definition_id),
    t.definition_id, t.tenant_id, COALESCE(j.lineage_root_job_id, j.job_id),
    r.execution_number,
    @p_event_message, @p_actor, @p_details_format_id, @p_details
FROM temp._rs_target t
LEFT JOIN {{schema}}.jobs j ON j.job_id = t.job_id
LEFT JOIN {{schema}}.jobs_state r ON r.job_id = t.job_id
WHERE t.action = 1 /* ControlAction.Applied */;

DELETE FROM {{schema}}.schedules_state
WHERE schedule_id IN (SELECT t.schedule_id FROM temp._rs_target t WHERE t.action = 1 /* ControlAction.Applied */);

DELETE FROM {{schema}}.schedules
WHERE schedule_id IN (SELECT t.schedule_id FROM temp._rs_target t WHERE t.action = 1 /* ControlAction.Applied */);

SELECT action, version FROM temp._rs_target;
