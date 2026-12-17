-- One row, and it waits for the row where extend_worker_leases skips it: the update takes its turn behind the
-- transactions that hold the row, then tests the row as they left it.
UPDATE r
SET lease_expires_at_utc = DATEADD(SECOND, @p_lease_ttl_seconds, SYSUTCDATETIME())
OUTPUT INSERTED.job_id
FROM {{schema}}.jobs_state r WITH (INDEX (pk_jobs_state), FORCESEEK, UPDLOCK, ROWLOCK)
WHERE
    r.job_id = @p_job_id
    AND r.execution_number = @p_execution_number
    AND r.leased_by_worker_id = @p_leased_by_worker_id
    AND r.job_status_code = 50 /* JobStatus.Executing */;
