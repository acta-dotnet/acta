UPDATE {{schema}}.workers
SET
    worker_status_code = 100 /* WorkerStatus.Stopped */,
    modified_at_utc = {{now}},
    version = version + 1
WHERE
    worker_id = @p_worker_id
    AND worker_status_code IN (10 /* WorkerStatus.Active */, 80 /* WorkerStatus.Draining */);

INSERT INTO {{schema}}.events (
    event_code,
    created_at_utc,
    namespace_id,
    worker_id,
    entity_code,
    entity_id)
SELECT
    49 /* EventCode.WorkerStopped */,
    {{now}},
    @p_namespace_id,
    w.worker_id,
    7 /* EntityKind.Worker */,
    w.worker_id
FROM {{schema}}.workers w
WHERE w.worker_id = @p_worker_id AND CHANGES() > 0;
