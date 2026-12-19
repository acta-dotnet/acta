-- Optional execution fence: lock jobs_state before alerts (unified lock order jobs_state -> jobs -> alerts).
SELECT FROM set_config(
    'acta.resolve_alert_fenced',
    CASE
        WHEN @p_execution_number::BIGINT IS NOT NULL
            AND NOT EXISTS (
                SELECT 1
                FROM (
                    SELECT r.job_id
                    FROM {{schema}}.jobs_state r
                    WHERE
                        r.job_id = @p_job_id
                        AND r.job_status_code = 50 /* JobStatus.Executing */
                        AND r.execution_number = @p_execution_number
                        AND r.leased_by_worker_id IS NOT DISTINCT FROM @p_leased_by_worker_id
                    FOR SHARE
                ) owner_lock
            )
            THEN '1'
        ELSE ''
    END,
    true
);

DO $$
BEGIN
    IF current_setting('acta.resolve_alert_fenced') = '1' THEN
        RAISE EXCEPTION 'ACTA:EXECUTION_FENCED:resolve_alert: the job is no longer executing this attempt.' USING ERRCODE = 'P0001';
    END IF;
END
$$;

/* A second resolve keeps the first instant and audits nothing. */
/* One batch, one transaction; only the final SELECT selects a column. The alert row is locked first. */
SELECT FROM (SELECT a.alert_id FROM {{schema}}.alerts a WHERE a.alert_ref = @p_alert_ref FOR UPDATE) resolve_alert_lock;

-- Same settlement as the automatic resolve: a queued notification for a condition an operator declared cleared
-- is cancelled, and an already-settled status stands as the record of what the send did.
WITH updated AS (
    UPDATE {{schema}}.alerts AS a
    SET
        resolved_at_utc = now(),
        delivery_status_code = CASE
            WHEN a.delivery_status_code IN (10 /* AlertDeliveryStatus.Pending */, 20 /* AlertDeliveryStatus.Retrying */)
                THEN 150 /* AlertDeliveryStatus.Suppressed */
            ELSE a.delivery_status_code
        END,
        retry_after_utc = NULL,
        modified_at_utc = now(),
        version = a.version + 1
    WHERE a.alert_ref = @p_alert_ref AND a.resolved_at_utc IS NULL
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
        2 /* EventCode.AlertResolved */, now(), u.namespace_id,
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
