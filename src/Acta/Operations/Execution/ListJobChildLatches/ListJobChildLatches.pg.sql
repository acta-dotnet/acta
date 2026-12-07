-- Settled child-outcome latches of the parent job, fenced to the executing attempt in one primary-key
-- seek on jobs_state left-joined to the checkpoints primary key (job_id, checkpoint_kind_code, checkpoint_name).
-- Zero rows means the attempt lost its fence; a single row with NULL checkpoint_name means the fence held with none settled.
SELECT c.checkpoint_name, c.value_format_id, c.value
FROM {{schema}}.jobs_state r
LEFT JOIN {{schema}}.checkpoints c
    ON c.job_id = r.job_id
    AND c.checkpoint_kind_code = 50 /* CheckpointKindCode.Child */
    AND c.checkpoint_status_code = 110 /* CheckpointStatusCode.Set */
WHERE
    r.job_id = @p_job_id
    AND r.job_status_code = 50 /* JobStatusCode.Executing */
    AND r.execution_number = @p_execution_number
    AND r.leased_by_worker_id IS NOT DISTINCT FROM @p_leased_by_worker_id
FOR SHARE OF r;
