-- One batch, one transaction; only the final SELECT selects a column.
-- Acquires the namespace's schedule lock exclusive before any row lock (docs/sql-internals.md, "Schedule lock"),
-- so removal never races with admission, settlement, pause/resume, or deploy.
SELECT
FROM {{schema}}.namespaces n, pg_advisory_xact_lock({{schedules_lock_key}}, n.namespace_id) AS remove_schedule_lock
WHERE n.namespace_name = @p_namespace_name;

SELECT FROM set_config('acta.remove_schedule_target', (
    SELECT json_agg(x)::TEXT
    FROM (
        SELECT
            CASE
                WHEN s.schedule_id IS NULL THEN 2 /* ControlAction.NotFound */
                WHEN s.schedule_origin_code <> 20 /* ScheduleOriginCode.Dynamic */ THEN 3 /* ControlAction.Rejected */
                ELSE 1 /* ControlAction.Applied */
            END AS action,
            s.schedule_id,
            s.namespace_id,
            s.job_id,
            s.definition_id,
            s.tenant_id,
            s.version
        FROM (SELECT 1) one
        LEFT JOIN (
            SELECT js.schedule_id, js.namespace_id, js.job_id, js.definition_id, js.tenant_id, js.schedule_origin_code, js.version
            FROM {{schema}}.namespaces n
            INNER JOIN {{schema}}.definitions d ON d.namespace_id = n.namespace_id AND d.definition_name = @p_job_name
            INNER JOIN {{schema}}.schedules js ON js.definition_id = d.definition_id AND js.schedule_name = @p_schedule_name
            WHERE n.namespace_name = @p_namespace_name
        ) s ON true
    ) x
), true);

INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id,
    entity_code, entity_id,
    definition_id, tenant_id, lineage_root_job_id,
    execution_number,
    event_message, actor, details_format_id, details
)
SELECT
    38 /* EventCode.ScheduleRemoved */, now(), t.namespace_id,
    CASE WHEN t.job_id IS NULL THEN 3 /* EntityCode.Definition */ ELSE 4 /* EntityCode.Job */ END,
    COALESCE(t.job_id, t.definition_id),
    t.definition_id, t.tenant_id, COALESCE(j.lineage_root_job_id, j.job_id),
    r.execution_number,
    @p_event_message, @p_actor, @p_details_format_id, @p_details
FROM json_to_recordset(current_setting('acta.remove_schedule_target')::json)
    AS t (action SMALLINT, schedule_id INT4, namespace_id INT4, job_id BIGINT, definition_id INT4, tenant_id INT4)
LEFT JOIN {{schema}}.jobs j ON j.job_id = t.job_id
LEFT JOIN {{schema}}.jobs_state r ON r.job_id = t.job_id
WHERE t.action = 1 /* ControlAction.Applied */;

DELETE FROM {{schema}}.schedules_state st
USING json_to_recordset(current_setting('acta.remove_schedule_target')::json) AS t (action SMALLINT, schedule_id INT4)
WHERE st.schedule_id = t.schedule_id AND t.action = 1 /* ControlAction.Applied */;

DELETE FROM {{schema}}.schedules js
USING json_to_recordset(current_setting('acta.remove_schedule_target')::json) AS t (action SMALLINT, schedule_id INT4)
WHERE js.schedule_id = t.schedule_id AND t.action = 1 /* ControlAction.Applied */;

SELECT
    t.action AS action,
    t.version AS version
FROM json_to_recordset(current_setting('acta.remove_schedule_target')::json) AS t (action SMALLINT, version BIGINT);
