-- One keyset page of the job's steps, newest first; the memoized result stays the engine's. The job's ref and its
-- reset count are what the step's idempotency key is derived from.
SELECT
    s.step_name AS name,
    s.step_status_code AS status,
    s.failure_message,
    s.created_at_utc,
    s.modified_at_utc,
    s.started_execution_number,
    s.recorded_execution_number,
    j.job_ref,
    COALESCE(c.version, 0) AS reset_count
FROM {{schema}}.steps s
INNER JOIN {{schema}}.jobs j ON j.job_id = s.job_id
LEFT JOIN {{schema}}.checkpoints c
    ON c.job_id = s.job_id
    AND c.checkpoint_kind_code = 70 /* CheckpointKindCode.Reset */
    AND c.checkpoint_name = 'sys.reset'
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
