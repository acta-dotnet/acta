WITH candidates AS (
    /* claim_jobs' due test: a Ready row always carries its due instant (ck_jobs_state_ready_due), and a
       Suspended row with a NULL instant is an unbounded wait that never comes due. */
    SELECT r.job_id
    FROM {{schema}}.jobs_state r
    WHERE
        r.job_id = @p_job_id
        AND r.namespace_id = @p_namespace_id
        AND r.job_status_code IN (10 /* JobStatusCode.Ready */, 20 /* JobStatusCode.Suspended */)
        AND r.next_run_at_utc IS NOT NULL
        AND r.next_run_at_utc <= now()
    FOR UPDATE OF r SKIP LOCKED
),
updated AS (
    UPDATE {{schema}}.jobs_state r
    SET
        job_status_code = 50 /* JobStatusCode.Executing */,
        execution_number = r.execution_number + 1,
        leased_by_worker_id = @p_leased_by_worker_id,
        lease_expires_at_utc = now() + (@p_lease_ttl_seconds * INTERVAL '1 second'),
        result_format_id = 0 /* JobPayloadFormat.None */,
        result = NULL,
        modified_at_utc = now(),
        version = r.version + 1
    FROM candidates c
    JOIN {{schema}}.jobs j ON j.job_id = c.job_id
    WHERE r.job_id = c.job_id
    RETURNING
        r.job_id, j.job_ref, j.job_kind_code, j.definition_id, j.parent_job_id, j.tenant_id,
        j.correlation_key, j.concurrency_key, j.input_format_id, j.input, j.event_recording_code,
        r.lane_id, r.job_priority_code, r.next_run_at_utc, r.execution_number, r.failure_count, j.created_at_utc
)
SELECT
    u.job_id,
    u.job_ref,
    u.job_kind_code,
    u.definition_id,
    u.parent_job_id,
    u.tenant_id,
    u.correlation_key,
    u.concurrency_key,
    u.input_format_id,
    u.input,
    u.event_recording_code,
    u.lane_id,
    u.job_priority_code,
    u.next_run_at_utc,
    u.execution_number,
    u.failure_count,
    u.created_at_utc,
    /* The claim instant, where the wait the execution records ends. */
    now() AS db_now
FROM updated u;
