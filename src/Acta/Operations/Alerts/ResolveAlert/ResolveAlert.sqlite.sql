SELECT ACTA_ERROR('ACTA:EXECUTION_FENCED:resolve_alert: the job is no longer executing this attempt.')
WHERE
    @p_execution_number IS NOT NULL
    AND NOT EXISTS (
        SELECT 1
        FROM {{schema}}.jobs_state r
        WHERE
            r.job_id = @p_job_id
            AND r.job_status_code = 50 /* JobStatus.Executing */
            AND r.execution_number = @p_execution_number
            AND r.leased_by_worker_id = @p_leased_by_worker_id
    );

DROP TABLE IF EXISTS temp._resolve_alert;

-- A second resolve keeps the first instant and audits nothing.
CREATE TEMP TABLE _resolve_alert AS
SELECT
    a.alert_id,
    a.alert_ref,
    a.namespace_id,
    a.job_id,
    a.acknowledged_at_utc,
    a.resolved_at_utc,
    CASE WHEN a.resolved_at_utc IS NOT NULL THEN 1 ELSE 0 END AS already_resolved,
    {{now}} AS now_utc
FROM {{schema}}.alerts a
WHERE a.alert_ref = @p_alert_ref;

INSERT INTO {{schema}}.events (
    event_code,
    created_at_utc,
    namespace_id,
    entity_code,
    entity_id,
    definition_id,
    tenant_id,
    lineage_root_job_id,
    event_message,
    actor,
    details_format_id,
    details)
SELECT
    2 /* EventCode.AlertResolved */,
    t.now_utc,
    t.namespace_id,
    1 /* EntityKind.Alert */,
    t.alert_id,
    j.definition_id,
    j.tenant_id,
    COALESCE(j.lineage_root_job_id, t.job_id),
    @p_event_message,
    @p_actor,
    @p_details_format_id,
    @p_details
FROM temp._resolve_alert t
LEFT JOIN {{schema}}.jobs j ON j.job_id = t.job_id
WHERE t.already_resolved = 0;

UPDATE {{schema}}.alerts
SET
    resolved_at_utc = (SELECT now_utc FROM temp._resolve_alert),
    -- Same settlement as the automatic resolve: a queued notification for a condition an operator declared cleared
    -- is cancelled, and an already-settled status stands as the record of what the send did.
    delivery_status_code = CASE
        WHEN delivery_status_code IN (10 /* AlertDeliveryStatus.Pending */, 20 /* AlertDeliveryStatus.Retrying */)
            THEN 150 /* AlertDeliveryStatus.Suppressed */
        ELSE delivery_status_code
    END,
    retry_after_utc = NULL,
    modified_at_utc = (SELECT now_utc FROM temp._resolve_alert),
    version = version + 1
WHERE
    alert_ref = @p_alert_ref
    AND EXISTS (SELECT 1 FROM temp._resolve_alert t WHERE t.already_resolved = 0);

SELECT
    CASE
        WHEN t.alert_id IS NULL THEN 2 /* ControlAction.NotFound */
        ELSE 1 /* ControlAction.Applied */
    END AS action,
    t.acknowledged_at_utc AS acknowledged_at_utc,
    CASE
        WHEN t.alert_id IS NULL THEN NULL
        WHEN t.already_resolved = 1 THEN t.resolved_at_utc
        ELSE t.now_utc
    END AS resolved_at_utc
FROM (SELECT @p_alert_ref AS qref) q
LEFT JOIN temp._resolve_alert t ON t.alert_ref = q.qref;
