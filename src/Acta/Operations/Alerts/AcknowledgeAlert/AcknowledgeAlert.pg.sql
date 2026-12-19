/* A second acknowledge keeps the first instant and audits nothing. */
/* One batch, one transaction; only the final SELECT selects a column. The alert row is locked first. */
SELECT FROM (SELECT a.alert_id FROM {{schema}}.alerts a WHERE a.alert_ref = @p_alert_ref FOR UPDATE) acknowledge_alert_lock;

WITH updated AS (
    UPDATE {{schema}}.alerts AS a
    SET
        acknowledged_at_utc = now(),
        modified_at_utc = now(),
        version = a.version + 1
    WHERE a.alert_ref = @p_alert_ref AND a.acknowledged_at_utc IS NULL
    RETURNING a.alert_id, a.namespace_id, a.job_id, a.acknowledged_at_utc, a.resolved_at_utc
),
audit AS (
    INSERT INTO {{schema}}.events (
        event_code, created_at_utc, namespace_id,
        entity_code, entity_id,
        definition_id, tenant_id, lineage_root_job_id,
        event_message, actor, details_format_id, details
    )
    SELECT
        1 /* EventCode.AlertAcknowledged */, now(), u.namespace_id,
        1 /* EntityKind.Alert */, u.alert_id,
        j.definition_id, j.tenant_id, COALESCE(j.lineage_root_job_id, u.job_id),
        @p_event_message, @p_actor, @p_details_format_id, @p_details
    FROM updated u
    LEFT JOIN {{schema}}.jobs j ON j.job_id = u.job_id
    RETURNING 1
)
SELECT
    CASE WHEN a.alert_id IS NULL THEN 2 /* ControlAction.NotFound */ ELSE 1 /* ControlAction.Applied */ END::SMALLINT AS action,
    COALESCE(a.acknowledged_at_utc, u.acknowledged_at_utc) AS acknowledged_at_utc,
    COALESCE(a.resolved_at_utc, u.resolved_at_utc) AS resolved_at_utc
FROM (SELECT 1) one
LEFT JOIN {{schema}}.alerts a ON a.alert_ref = @p_alert_ref
LEFT JOIN updated u ON true;
