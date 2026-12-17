-- SQLite has one writer, so extend_worker_leases never skips a row and nothing calls this there.
UPDATE {{schema}}.jobs_state
SET lease_expires_at_utc = {{now}} + (@p_lease_ttl_seconds) * 1000
WHERE
    job_id = @p_job_id
    AND execution_number = @p_execution_number
    AND leased_by_worker_id = @p_leased_by_worker_id
    AND job_status_code = 50 /* JobStatus.Executing */
RETURNING job_id;
