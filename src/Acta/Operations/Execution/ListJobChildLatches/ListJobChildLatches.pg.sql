-- Settled child latches for the requested names, fenced to the executing attempt via jobs_state PK left-joined to
-- checkpoints PK. Zero rows means the fence was lost; one row with NULL checkpoint_name means none settled.
SELECT c.checkpoint_name, c.value_format_id, c.value
FROM {{schema}}.jobs_state r
LEFT JOIN (
    SELECT c.job_id, c.checkpoint_name, c.value_format_id, c.value
    FROM json_array_elements_text(@p_names::json) AS n (checkpoint_name)
    INNER JOIN {{schema}}.checkpoints c
        ON
            c.job_id = @p_job_id
            AND c.checkpoint_kind_code = 50 /* CheckpointKindCode.Child */
            AND c.checkpoint_name = n.checkpoint_name
            AND c.checkpoint_status_code = 110 /* CheckpointStatusCode.Set */
) c ON c.job_id = r.job_id
WHERE
    r.job_id = @p_job_id
    AND r.job_status_code = 50 /* JobStatusCode.Executing */
    AND r.execution_number = @p_execution_number
    AND r.leased_by_worker_id IS NOT DISTINCT FROM @p_leased_by_worker_id;
