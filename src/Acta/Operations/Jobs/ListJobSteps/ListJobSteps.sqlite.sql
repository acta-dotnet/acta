-- One keyset page of the job's steps, newest first; the memoized result stays the engine's. The job's ref is what
-- the reader computes each step's idempotency key from, with the step's name.
SELECT
    s.step_name AS name,
    s.step_status_code AS status,
    s.failure_message,
    s.created_at_utc,
    s.modified_at_utc,
    s.started_execution_number,
    s.recorded_execution_number,
    j.job_ref
FROM {{schema}}.steps s
INNER JOIN {{schema}}.jobs j ON j.job_id = s.job_id
WHERE
    s.job_id = @p_job_id
    AND (
        @p_cursor_created_at_utc IS NULL
        OR s.created_at_utc < @p_cursor_created_at_utc
        OR (s.created_at_utc = @p_cursor_created_at_utc AND s.step_name < @p_cursor_step_name)
    )
ORDER BY s.created_at_utc DESC, s.step_name DESC
LIMIT @p_take;

SELECT CASE WHEN @p_include_total IS NOT NULL THEN (SELECT COUNT(*) FROM {{schema}}.steps s WHERE s.job_id = @p_job_id) END;
