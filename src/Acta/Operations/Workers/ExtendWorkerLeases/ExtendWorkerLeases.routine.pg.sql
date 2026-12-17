CREATE OR REPLACE FUNCTION {{schema}}.extend_worker_leases(
    p_leased_by_worker_id INT4,
    p_lease_ttl_seconds INT4,
    p_draining BOOLEAN,
    p_job_ids BIGINT[],
    p_execution_numbers BIGINT[],
    p_lock_kind_codes SMALLINT [],
    p_lock_keys VARCHAR [],
    p_lock_slots BIGINT [],
    p_hold_tokens UUID[],
    p_recovery_interval_seconds INT4
)
RETURNS TABLE (
    job_id BIGINT,
    execution_number BIGINT,
    hold_token UUID,
    renewed BOOLEAN,
    definitions_modified_at_utc TIMESTAMPTZ,
    recovery_claimed BOOLEAN
)
LANGUAGE plpgsql
AS $$
DECLARE
    v_new_expiry TIMESTAMPTZ := now() + (p_lease_ttl_seconds * INTERVAL '1 second');
    v_namespace_id INT4;
    v_was_dead BOOLEAN;
    v_recovery_claimed BOOLEAN;
BEGIN
    /* The status the heartbeat replaces is read so that a mark-dead that landed first is seen. */
    /* PostgreSQL reads it under the row's lock. */
    SELECT w.namespace_id, w.worker_status_code = 200 /* WorkerStatus.Dead */
    INTO v_namespace_id, v_was_dead
    FROM {{schema}}.workers w
    WHERE w.worker_id = p_leased_by_worker_id
    FOR UPDATE;

    UPDATE {{schema}}.workers
    SET
        last_seen_at_utc = now(),
        expires_at_utc = v_new_expiry,
        -- A worker marked Dead through a database outage longer than its dead-after window is alive again the moment it
        -- heartbeats; Stopped stays Stopped.
        worker_status_code = CASE
            WHEN p_draining AND worker_status_code IN (10 /* WorkerStatus.Active */, 200 /* WorkerStatus.Dead */)
                THEN 80 /* WorkerStatus.Draining */
            WHEN worker_status_code = 200 /* WorkerStatus.Dead */ THEN 10 /* WorkerStatus.Active */
            ELSE worker_status_code
        END,
        modified_at_utc = now(),
        version = version + 1
    WHERE worker_id = p_leased_by_worker_id;

    -- A worker marked Dead that heartbeats is alive again, and says so as its registration did.
    IF v_was_dead THEN
        INSERT INTO {{schema}}.events (event_code, created_at_utc, namespace_id, worker_id, entity_code, entity_id)
        VALUES (
            48 /* EventCode.WorkerStarted */, now(), v_namespace_id, p_leased_by_worker_id,
            7 /* EntityKind.Worker */, p_leased_by_worker_id
        );
    END IF;

    /* Lock holds renew first. A renewed hold is answered by its token so a worker tells stale and current holds
       apart; a hold whose token moved is not answered, and the attempt that relied on it stops. */
    /* AcquireLock fences jobs_state -> locks and jobs_state below uses SKIP LOCKED, so the two never deadlock. */
    RETURN QUERY
    UPDATE {{schema}}.locks k
    SET expires_at_utc = v_new_expiry
    FROM unnest(p_lock_kind_codes, p_lock_keys, p_lock_slots, p_hold_tokens) AS h (lock_kind_code, lock_key, slot, hold_token)
    WHERE
        k.namespace_id = v_namespace_id
        AND k.lock_kind_code = h.lock_kind_code
        AND k.lock_key = h.lock_key
        AND k.slot = h.slot
        AND k.hold_token = h.hold_token
    RETURNING NULL::BIGINT, NULL::BIGINT, k.hold_token, TRUE, NULL::TIMESTAMPTZ, FALSE;

    /* Push the held executions' leases forward. Only a row this worker still leases at the execution the process
       holds is answered, so a row the process lost lapses and recovery takes it. Deliberately no version bump: a
       lease refresh is not a claim-generation change. */
    /* A row another transaction holds is skipped and reported unrenewed, so the renewal never waits
       (docs/sql-internals.md, "Explicit exceptions and maintenance"). */
    RETURN QUERY
    WITH held AS (
        SELECT h.job_id, h.execution_number
        FROM unnest(p_job_ids, p_execution_numbers) AS h (job_id, execution_number)
    ),
    -- Both reads find the held rows by pk_jobs_state probes: "=" in the worker test would imply
    -- ix_jobs_state_worker_inflight's filter and let a generic plan walk the worker's range of it
    -- (docs/sql-internals.md, "Locking reads seek").
    matched AS (
        SELECT r0.job_id, r0.execution_number
        FROM {{schema}}.jobs_state r0
        WHERE
            (r0.job_id, r0.execution_number) IN (SELECT h.job_id, h.execution_number FROM held h)
            AND r0.leased_by_worker_id IS NOT DISTINCT FROM p_leased_by_worker_id
            AND r0.job_status_code = 50 /* JobStatus.Executing */
    ),
    locked AS (
        SELECT r1.job_id
        FROM {{schema}}.jobs_state r1
        WHERE
            (r1.job_id, r1.execution_number) IN (SELECT h.job_id, h.execution_number FROM held h)
            AND r1.leased_by_worker_id IS NOT DISTINCT FROM p_leased_by_worker_id
            AND r1.job_status_code = 50 /* JobStatus.Executing */
        ORDER BY r1.job_id
        FOR UPDATE SKIP LOCKED
    ),
    extended AS (
        UPDATE {{schema}}.jobs_state r
        SET lease_expires_at_utc = v_new_expiry
        WHERE r.job_id IN (SELECT l.job_id FROM locked l)
        RETURNING r.job_id
    )
    SELECT m.job_id, m.execution_number, NULL::UUID, e.job_id IS NOT NULL, NULL::TIMESTAMPTZ, FALSE
    FROM matched m
    LEFT JOIN extended e ON e.job_id = m.job_id;

    /* Takes the namespace's recovery pass when it is due, moving the next one an interval out; this worker runs it. */
    /* A namespace row another transaction holds is skipped, so the heartbeat never waits on it. */
    IF p_recovery_interval_seconds IS NOT NULL THEN
        UPDATE {{schema}}.namespaces n
        SET recovery_due_at_utc = now() + (p_recovery_interval_seconds * INTERVAL '1 second')
        WHERE n.namespace_id = (
            SELECT n0.namespace_id
            FROM {{schema}}.namespaces n0
            WHERE n0.namespace_id = v_namespace_id AND (n0.recovery_due_at_utc IS NULL OR n0.recovery_due_at_utc <= now())
            FOR UPDATE SKIP LOCKED
        )
        RETURNING TRUE INTO v_recovery_claimed;
    END IF;

    -- The namespace's newest definition change: the worker re-reads its catalog only when it moves.
    RETURN QUERY
    SELECT NULL::BIGINT, NULL::BIGINT, NULL::UUID, FALSE, MAX(d.modified_at_utc), COALESCE(v_recovery_claimed, FALSE)
    FROM {{schema}}.definitions d
    WHERE d.namespace_id = v_namespace_id;
END;
$$;
