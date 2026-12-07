-- Succeeded steps of the job, fenced to the executing attempt in one primary-key seek on jobs_state
-- left-joined to the steps primary key (job_id, step_name). Zero rows means the attempt lost its fence;
-- a single row with NULL step_name means the fence held and no steps have succeeded yet.
SELECT s.step_name, s.result_format_id, s.result
FROM {{schema}}.jobs_state r
LEFT JOIN {{schema}}.steps s
    ON s.job_id = r.job_id
    AND s.step_status_code = 100 /* StepStatusCode.Succeeded */
WHERE
    r.job_id = @p_job_id
    AND r.job_status_code = 50 /* JobStatusCode.Executing */
    AND r.execution_number = @p_execution_number
    AND r.leased_by_worker_id IS NOT DISTINCT FROM @p_leased_by_worker_id
FOR SHARE OF r;
