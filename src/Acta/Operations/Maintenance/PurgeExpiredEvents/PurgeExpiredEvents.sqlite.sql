-- SQLite owns one immediate transaction for the file.
DROP TABLE IF EXISTS temp._purge_events;

-- A batch reads on from the position its pass gives, so no batch reads the index entries an earlier one deleted.
CREATE TEMP TABLE _purge_events AS
SELECT e.event_id, e.created_at_utc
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
            SELECT 1 FROM json_each(@p_protected_job_ids) p WHERE json_extract(p.value, '$.job_id') = e.entity_id
        )
    )
    -- The event of a timed-out wait that ended a job stays while the job stays as it ended: a restart reads in it
    -- which wait to reopen. Its details are searched as bytes and never decoded, so a row whose details are not text
    -- cannot fail the pass.
    AND NOT (
        e.entity_code = 4 /* EntityKind.Job */
        AND e.event_code IN (13 /* EventCode.JobFailed */, 8 /* EventCode.JobCancelled */)
        AND COALESCE(CASE WHEN e.details_format_id = 1 /* JobPayloadFormat.Json */ THEN instr(e.details, CAST('"wait-timed-out"' AS BLOB)) END, 0) > 0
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
LIMIT @p_batch_size;

DELETE FROM {{schema}}.events WHERE event_id IN (SELECT p.event_id FROM temp._purge_events p);

SELECT
    (SELECT COUNT(*) FROM temp._purge_events) AS deleted_count,
    COALESCE(l.created_at_utc, @p_after_created_utc) AS last_created_utc,
    COALESCE(l.event_id, @p_after_event_id) AS last_event_id
FROM (SELECT 1 AS one) o
LEFT JOIN (
    SELECT p.created_at_utc, p.event_id FROM temp._purge_events p ORDER BY p.created_at_utc DESC, p.event_id DESC LIMIT 1
) l ON 1 = 1;
