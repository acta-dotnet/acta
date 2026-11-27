-- One batch, one transaction; only the final SELECT selects a column. The alert row is locked; a second
-- resolve keeps the first instant and audits nothing.
SELECT FROM (SELECT a.alert_id FROM {{schema}}.alerts a WHERE a.alert_ref = @p_alert_ref FOR UPDATE) resolve_alert_lock;

-- The audit reads the locked row before the update below writes it.
INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id,
    entity_code, entity_id,
    definition_id, tenant_id, lineage_root_job_id,
    event_message, actor, details_format_id, details
)
SELECT
    2 /* EventCode.AlertResolved */, now(), a.namespace_id,
    1 /* EntityCode.Alert */, a.alert_id,
    j.definition_id, j.tenant_id, COALESCE(j.lineage_root_job_id, a.job_id),
    @p_event_message, @p_actor, @p_details_format_id, @p_details
FROM {{schema}}.alerts a
LEFT JOIN {{schema}}.jobs j ON j.job_id = a.job_id
WHERE a.alert_ref = @p_alert_ref AND a.resolved_at_utc IS NULL;

-- Same settlement as the automatic resolve: a queued notification for a condition an operator declared cleared
-- is cancelled, and an already-settled status stands as the record of what the send did.
UPDATE {{schema}}.alerts
SET
    resolved_at_utc = now(),
    delivery_status_code = CASE
        WHEN delivery_status_code IN (10 /* AlertDeliveryStatusCode.Pending */, 20 /* AlertDeliveryStatusCode.Retrying */)
            THEN 150 /* AlertDeliveryStatusCode.Suppressed */
        ELSE delivery_status_code
    END,
    retry_after_utc = NULL,
    modified_at_utc = now(),
    version = version + 1
WHERE alert_ref = @p_alert_ref AND resolved_at_utc IS NULL;

SELECT
    CASE WHEN a.alert_id IS NULL THEN 2 /* ControlAction.NotFound */ ELSE 1 /* ControlAction.Applied */ END::SMALLINT AS action,
    a.acknowledged_at_utc AS acknowledged_at_utc,
    a.resolved_at_utc AS resolved_at_utc
FROM (SELECT 1) one
LEFT JOIN {{schema}}.alerts a ON a.alert_ref = @p_alert_ref;
