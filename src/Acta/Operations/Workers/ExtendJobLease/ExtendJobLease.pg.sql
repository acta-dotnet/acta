-- One row, and it waits for the row where extend_worker_leases skips it: the update takes its turn behind the
-- transactions that hold the row, then tests the row as they left it.
UPDATE {{schema}}.jobs_state r
SET lease_expires_at_utc = now() + (@p_lease_ttl_seconds * INTERVAL '1 second')
WHERE
    r.job_id = @p_job_id
    AND r.execution_number = @p_execution_number
    AND r.leased_by_worker_id = @p_leased_by_worker_id
    AND r.job_status_code = 50 /* JobStatus.Executing */
RETURNING r.job_id;
