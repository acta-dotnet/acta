-- Optional execution fence: refuses a superseded attempt before acquiring the lock.
SELECT ACTA_ERROR('ACTA:EXECUTION_FENCED:acquire_lock: the job is no longer executing this attempt.')
WHERE
    @p_execution_number IS NOT NULL
    AND NOT EXISTS (
        SELECT 1
        FROM {{schema}}.jobs_state r
        WHERE
            r.job_id = @p_job_id
            AND r.job_status_code = 50 /* JobStatus.Executing */
            AND r.execution_number = @p_execution_number
            AND r.leased_by_worker_id = @p_leased_by_worker_id
    );

INSERT INTO {{schema}}.locks (namespace_id, lock_kind_code, lock_key, slot, job_id, expires_at_utc, hold_token)
VALUES (
    @p_namespace_id,
    10 /* LockKind.Lock */,
    @p_lock_key,
    0,
    @p_job_id,
    {{now}} + (@p_lease_ttl_seconds) * 1000,
    @p_hold_token
)
ON CONFLICT (namespace_id, lock_kind_code, lock_key, slot) DO UPDATE
SET
    job_id = excluded.job_id,
    expires_at_utc = excluded.expires_at_utc,
    hold_token = excluded.hold_token
WHERE {{schema}}_locks.expires_at_utc <= {{now}}
RETURNING hold_token, {{now}} AS taken_at_utc;
