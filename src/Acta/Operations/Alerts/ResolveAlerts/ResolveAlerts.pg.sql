/* The job row first, then its alert rows (docs/sql-internals.md, "Alert lock order"). */
/* One batch, one transaction. Retention's job sweep holds the job row FOR UPDATE while it deletes the job's
   alerts. FOR SHARE, not FOR KEY SHARE: see that section. */
SELECT FROM (SELECT j.job_id FROM {{schema}}.jobs j WHERE j.job_id = @p_job_id FOR SHARE) resolve_alerts_lock;

-- Its open alerts in id order, each row locked before the write (same section): CockroachDB sends an update's row and its
-- index entries at once, so an update that had not locked the row could hold an entry the row's holder needs.
WITH resolve_alerts_row_lock AS (
    SELECT a.alert_id
    FROM unnest(ARRAY(
        SELECT a.alert_id
        FROM {{schema}}.alerts a
        WHERE a.namespace_id = @p_namespace_id AND a.job_id = @p_job_id AND a.resolved_at_utc IS NULL
        ORDER BY a.alert_id
    )) AS k (alert_id)
    CROSS JOIN LATERAL (
        SELECT a.alert_id
        FROM {{schema}}.alerts a
        WHERE a.alert_id = k.alert_id
        FOR UPDATE OF a
    ) a
)
UPDATE {{schema}}.alerts a
SET
    resolved_at_utc = now(),
    last_projected_execution_number = @p_source_execution_number,
    /* Closing the incident settles its delivery too: a notification queued for a condition that has
       cleared is cancelled rather than sent, which is what Suppressed already means. An already-settled
       row keeps its status: it records what actually happened to the send, and a resolve does not edit it. */
    delivery_status_code = CASE
        WHEN a.delivery_status_code IN (10 /* AlertDeliveryStatus.Pending */, 20 /* AlertDeliveryStatus.Retrying */)
            THEN 150 /* AlertDeliveryStatus.Suppressed */
        ELSE a.delivery_status_code
    END,
    retry_after_utc = NULL,
    modified_at_utc = now(),
    version = a.version + 1
FROM resolve_alerts_row_lock k
WHERE
    a.alert_id = k.alert_id
    AND a.namespace_id = @p_namespace_id
    AND a.job_id = @p_job_id
    AND a.alert_kind_code IN (
        10 /* AlertKind.FirstFailure */, 20 /* AlertKind.ThresholdReached */, 30 /* AlertKind.FinalFailure */
    )
    AND a.resolved_at_utc IS NULL
    AND (a.last_projected_execution_number IS NULL OR a.last_projected_execution_number < @p_source_execution_number);
