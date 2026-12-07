-- Settled child latches for the requested names, fenced to the executing attempt via jobs_state PK left-joined to
-- checkpoints PK. Zero rows means the fence was lost; one row with NULL checkpoint_name means none settled.
SELECT c.checkpoint_name, c.value_format_id, c.value
FROM {{schema}}.jobs_state r WITH (FORCESEEK)
LEFT JOIN (
    SELECT c.job_id, c.checkpoint_name, c.value_format_id, c.value
    FROM OPENJSON (@p_names) AS n
    INNER JOIN {{schema}}.checkpoints c WITH (FORCESEEK (pk_checkpoints (job_id, checkpoint_kind_code, checkpoint_name)))
        ON
            c.job_id = @p_job_id
            AND c.checkpoint_kind_code = 50 /* CheckpointKindCode.Child */
            AND c.checkpoint_name = CAST(n.[value] COLLATE Latin1_General_100_BIN2_UTF8 AS VARCHAR(128))
            AND c.checkpoint_status_code = 110 /* CheckpointStatusCode.Set */
) c ON c.job_id = r.job_id
WHERE
    r.job_id = @p_job_id
    AND r.job_status_code = 50 /* JobStatusCode.Executing */
    AND r.execution_number = @p_execution_number
    AND r.leased_by_worker_id = @p_leased_by_worker_id
OPTION (FORCE ORDER, LOOP JOIN);
