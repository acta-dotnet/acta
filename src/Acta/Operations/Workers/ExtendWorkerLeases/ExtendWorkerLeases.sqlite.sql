UPDATE {{schema}}.workers
SET
    last_seen_at_utc = {{now}},
    expires_at_utc = {{now}} + (@p_lease_ttl_seconds) * 1000,
    worker_status_code = CASE
        WHEN @p_draining = 1 AND worker_status_code = 10 /* WorkerStatus.Active */ THEN 80 /* WorkerStatus.Draining */
        ELSE worker_status_code
    END,
    modified_at_utc = {{now}},
    version = version + 1
WHERE worker_id = @p_leased_by_worker_id;

/* A worker marked Dead through a database outage longer than its dead-after window is alive again the moment it
   heartbeats; Stopped stays Stopped. */
/* On SQLite it is a statement of its own, which changes() reports to the event below. */
UPDATE {{schema}}.workers
SET worker_status_code = CASE WHEN @p_draining = 1 THEN 80 /* WorkerStatus.Draining */ ELSE 10 /* WorkerStatus.Active */ END
WHERE worker_id = @p_leased_by_worker_id AND worker_status_code = 200 /* WorkerStatus.Dead */;

-- A worker marked Dead that heartbeats is alive again, and says so as its registration did.
INSERT INTO {{schema}}.events (event_code, created_at_utc, namespace_id, worker_id, entity_code, entity_id)
SELECT 48 /* EventCode.WorkerStarted */, {{now}}, w.namespace_id, w.worker_id, 7 /* EntityKind.Worker */, w.worker_id
FROM {{schema}}.workers w
WHERE w.worker_id = @p_leased_by_worker_id AND changes() > 0;

/* Lock holds renew first. A renewed hold is answered by its token so a worker tells stale and current holds
   apart; a hold whose token moved is not answered, and the attempt that relied on it stops. */
/* SQLite renews them straight from json_each in one UPDATE with RETURNING. */
UPDATE {{schema}}.locks AS k
SET expires_at_utc = {{now}} + (@p_lease_ttl_seconds) * 1000
FROM json_each(@p_locks) h
WHERE
    k.namespace_id = (SELECT w.namespace_id FROM {{schema}}.workers w WHERE w.worker_id = @p_leased_by_worker_id)
    AND k.lock_kind_code = json_extract(h.value, '$.lock_kind_code')
    AND k.lock_key = json_extract(h.value, '$.lock_key')
    AND k.slot = json_extract(h.value, '$.slot')
    AND k.hold_token = json_extract(h.value, '$.hold_token')
RETURNING
    NULL AS job_id,
    NULL AS execution_number,
    hold_token,
    1 AS renewed,
    NULL AS definitions_modified_at_utc,
    0 AS recovery_claimed;

/* Push the held executions' leases forward. Only a row this worker still leases at the execution the process
   holds is answered, so a row the process lost lapses and recovery takes it. Deliberately no version bump: a
   lease refresh is not a claim-generation change. */
/* SQLite drives the update straight from json_each into pk_jobs_state. It runs one writer, so no row is held by
   another transaction and none is skipped. */
UPDATE {{schema}}.jobs_state AS r
SET lease_expires_at_utc = {{now}} + (@p_lease_ttl_seconds) * 1000
FROM json_each(@p_executions) h
WHERE
    r.job_id = json_extract(h.value, '$.job_id')
    AND r.execution_number = json_extract(h.value, '$.execution_number')
    AND r.leased_by_worker_id = @p_leased_by_worker_id
    AND r.job_status_code = 50 /* JobStatus.Executing */
RETURNING
    job_id,
    execution_number,
    NULL AS hold_token,
    1 AS renewed,
    NULL AS definitions_modified_at_utc,
    0 AS recovery_claimed;

/* Takes the namespace's recovery pass when it is due, moving the next one an interval out; this worker runs it. */
/* On SQLite changes() reports it to the answer below. */
UPDATE {{schema}}.namespaces
SET recovery_due_at_utc = {{now}} + @p_recovery_interval_seconds * 1000
WHERE
    @p_recovery_interval_seconds IS NOT NULL
    AND namespace_id = (SELECT w.namespace_id FROM {{schema}}.workers w WHERE w.worker_id = @p_leased_by_worker_id)
    AND (recovery_due_at_utc IS NULL OR recovery_due_at_utc <= {{now}});

-- The namespace's newest definition change: the worker re-reads its catalog only when it moves.
SELECT
    NULL AS job_id,
    NULL AS execution_number,
    NULL AS hold_token,
    0 AS renewed,
    MAX(d.modified_at_utc) AS definitions_modified_at_utc,
    CHANGES() AS recovery_claimed
FROM {{schema}}.definitions d
WHERE d.namespace_id = (SELECT w.namespace_id FROM {{schema}}.workers w WHERE w.worker_id = @p_leased_by_worker_id);
