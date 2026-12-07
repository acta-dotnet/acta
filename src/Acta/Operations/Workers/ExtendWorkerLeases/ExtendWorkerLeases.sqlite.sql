-- A worker marked Dead that heartbeats is alive again, and says so as its registration did. The event is written
-- before the update replaces the status it reads.
INSERT INTO {{schema}}.events (event_code, created_at_utc, namespace_id, worker_id, entity_code, entity_id)
SELECT 47 /* EventCode.WorkerStarted */, {{now}}, w.namespace_id, w.worker_id, 7 /* EntityCode.Worker */, w.worker_id
FROM {{schema}}.workers w
WHERE w.worker_id = @p_leased_by_worker_id AND w.worker_status_code = 200 /* WorkerStatusCode.Dead */;

UPDATE {{schema}}.workers
SET
    last_seen_at_utc = {{now}},
    expires_at_utc = {{now}} + (@p_lease_ttl_seconds) * 1000,
    -- A worker marked Dead through a database outage longer than its dead-after window is alive again the
    -- moment it heartbeats; Stopped stays Stopped.
    worker_status_code = CASE
        WHEN @p_draining = 1 AND worker_status_code IN (10 /* WorkerStatusCode.Active */, 200 /* WorkerStatusCode.Dead */)
            THEN 80 /* WorkerStatusCode.Draining */
        WHEN worker_status_code = 200 /* WorkerStatusCode.Dead */ THEN 10 /* WorkerStatusCode.Active */
        ELSE worker_status_code
    END,
    modified_at_utc = {{now}},
    version = version + 1
WHERE worker_id = @p_leased_by_worker_id;

-- Renew held locks directly via UPDATE ... FROM json_each + RETURNING with no temp tables.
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

-- Push held executions' leases forward by driving directly from json_each into pk_jobs_state (no version bump).
UPDATE {{schema}}.jobs_state AS r
SET lease_expires_at_utc = {{now}} + (@p_lease_ttl_seconds) * 1000
FROM json_each(@p_executions) h
WHERE
    r.job_id = json_extract(h.value, '$.job_id')
    AND r.execution_number = json_extract(h.value, '$.execution_number')
    AND r.leased_by_worker_id = @p_leased_by_worker_id
    AND r.job_status_code = 50 /* JobStatusCode.Executing */
RETURNING
    job_id,
    execution_number,
    NULL AS hold_token,
    1 AS renewed,
    NULL AS definitions_modified_at_utc,
    0 AS recovery_claimed;

-- Takes the namespace's recovery pass when it is due, moving the next one an interval out; changes() reports it.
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
