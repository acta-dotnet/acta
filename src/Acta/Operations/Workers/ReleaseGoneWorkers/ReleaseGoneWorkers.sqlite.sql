-- A released worker still Active or Draining turns Dead, as the dead-worker sweep would turn it.
DROP TABLE IF EXISTS temp._released_workers;

CREATE TEMP TABLE _released_workers AS
SELECT w.worker_id, w.namespace_id
FROM {{schema}}.workers w
WHERE
    w.worker_id IN (SELECT g.value FROM json_each(@p_worker_ids) g)
    AND w.worker_status_code IN (10 /* WorkerStatus.Active */, 80 /* WorkerStatus.Draining */);

UPDATE {{schema}}.workers
SET
    worker_status_code = 200 /* WorkerStatus.Dead */,
    modified_at_utc = {{now}},
    version = version + 1
WHERE worker_id IN (SELECT d.worker_id FROM temp._released_workers d);

INSERT INTO {{schema}}.events (
    event_code,
    created_at_utc,
    namespace_id,
    worker_id,
    entity_code,
    entity_id)
SELECT
    47 /* EventCode.WorkerDied */,
    {{now}},
    d.namespace_id,
    d.worker_id,
    7 /* EntityKind.Worker */,
    d.worker_id
FROM temp._released_workers d;

-- The holds its executing jobs took, a RunWithLockAsync lock or a concurrency slot, free now; a rate meter's rows
-- hold nothing and stay.
UPDATE {{schema}}.locks
SET expires_at_utc = {{now}}
WHERE
    expires_at_utc > {{now}}
    AND lock_kind_code IN (10 /* LockKind.Lock */, 20 /* LockKind.Concurrency */)
    AND EXISTS (
        SELECT 1
        FROM {{schema}}.jobs_state r
        WHERE
            r.job_id = {{schema}}_locks.job_id
            AND r.leased_by_worker_id IN (SELECT g.value FROM json_each(@p_worker_ids) g)
            AND r.job_status_code = 50 /* JobStatus.Executing */
            AND r.namespace_id = {{schema}}_locks.namespace_id
    );

-- Its leases lapse now, so the recovery pass that follows reclaims the jobs. A lease write bumps no version.
UPDATE {{schema}}.jobs_state
SET lease_expires_at_utc = {{now}} - 1
WHERE
    leased_by_worker_id IN (SELECT g.value FROM json_each(@p_worker_ids) g)
    AND job_status_code = 50 /* JobStatus.Executing */
    AND lease_expires_at_utc >= {{now}};
