-- Every step row of the job and its reset count on each row, fenced to the executing attempt: one primary-key seek on
-- jobs_state, left-joined to the reset record and to the job's steps. No row means the attempt lost its fence; one row
-- with a NULL step_name means the fence held and the job has no step row.
SELECT s.step_name, s.step_status_code, s.result_format_id, s.result, COALESCE(c.version, 0) AS reset_count
FROM {{schema}}.jobs_state r
LEFT JOIN {{schema}}.checkpoints c
    ON c.job_id = r.job_id
    AND c.checkpoint_kind_code = 70 /* CheckpointKindCode.Reset */
    AND c.checkpoint_name = 'sys.reset'
LEFT JOIN {{schema}}.steps s ON s.job_id = r.job_id
WHERE
    r.job_id = @p_job_id
    AND r.job_status_code = 50 /* JobStatusCode.Executing */
    AND r.execution_number = @p_execution_number
    AND r.leased_by_worker_id = @p_leased_by_worker_id
OPTION (FORCE ORDER, LOOP JOIN);
