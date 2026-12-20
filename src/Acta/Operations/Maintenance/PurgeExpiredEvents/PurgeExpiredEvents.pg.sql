/* A batch reads on from the position its pass gives, so no batch reads the index entries an earlier one deleted. */
/* The position is in pk_events order (namespace_id, created_at_utc, event_id), so each delete seeks pk_events
   directly. */
-- Materialized, so the locking read runs once: run again per row, it would lock other rows and delete past the batch.
WITH event_del AS MATERIALIZED (
    SELECT e.namespace_id, e.created_at_utc, e.event_id
    FROM {{schema}}.events e
    WHERE
        e.namespace_id = @p_namespace_id
        AND e.created_at_utc < @p_cutoff_utc
        AND e.created_at_utc >= @p_after_created_utc
        AND (e.created_at_utc > @p_after_created_utc OR e.event_id > @p_after_event_id)
        AND (
            @p_protected_job_ids IS NULL
            OR e.entity_code <> 4 /* EntityKind.Job */
            OR NOT EXISTS (
                SELECT 1
                FROM jsonb_to_recordset(@p_protected_job_ids::jsonb) AS p (job_id BIGINT)
                WHERE p.job_id = e.entity_id
            )
        )
        /* The event of a timed-out wait that ended a job stays while the job stays as it ended: a restart reads in it
           which wait to reopen. Its details are searched as bytes and never decoded, so a row whose details are not text
           cannot fail the pass. */
        AND NOT (
            e.entity_code = 4 /* EntityKind.Job */
            AND e.event_code IN (13 /* EventCode.JobFailed */, 8 /* EventCode.JobCancelled */)
            AND COALESCE(CASE WHEN e.details_format_id = 1 /* JobPayloadFormat.Json */ THEN position(convert_to('"wait-timed-out"', 'UTF8') IN e.details) END, 0) > 0
            AND EXISTS (
                SELECT 1
                FROM {{schema}}.jobs_state r
                WHERE
                    r.job_id = e.entity_id
                    AND r.execution_number = e.execution_number
                    AND r.job_status_code IN (200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
            )
        )
    ORDER BY e.created_at_utc, e.event_id
    LIMIT @p_batch_size
    FOR UPDATE OF e SKIP LOCKED
),
deleted AS (
    DELETE FROM {{schema}}.events e
    USING event_del d
    WHERE e.namespace_id = d.namespace_id AND e.created_at_utc = d.created_at_utc AND e.event_id = d.event_id
    RETURNING 1
)
SELECT
    (SELECT count(*)::INT4 FROM event_del) AS deleted_count,
    COALESCE(l.created_at_utc, @p_after_created_utc) AS last_created_utc,
    COALESCE(l.event_id, @p_after_event_id) AS last_event_id
FROM (SELECT 1) one
LEFT JOIN (SELECT d.created_at_utc, d.event_id FROM event_del d ORDER BY d.created_at_utc DESC, d.event_id DESC LIMIT 1) l ON true;
