DROP TABLE IF EXISTS temp._repair_start;
DROP TABLE IF EXISTS temp._repair_window;
DROP TABLE IF EXISTS temp._repair_lanes;

/* A pass visits at most 1,000 of the namespace's lanes from a random id between its lowest and highest lane id,
   with wrap, seeks each head, and repairs at most 100 stranded ones in visiting order; a stranded lane's first
   unfinished member by position is Blocked. Every lane is visited eventually. */
/* On SQLite the immediate transaction is the lanes' mutex, and stands for the schedule lock and the row locks
   the servers take. */
CREATE TEMP TABLE _repair_start AS
SELECT b.lo + ABS(RANDOM()) % (b.hi - b.lo + 1) AS start_id
FROM (
    -- SQLite seeks one end of the namespace's lanes only for a lone MIN or MAX; one aggregate holding both reads them all.
    SELECT
        (SELECT MIN(l.lane_id) FROM {{schema}}.lanes l WHERE l.namespace_id = @p_namespace_id) AS lo,
        (SELECT MAX(l.lane_id) FROM {{schema}}.lanes l WHERE l.namespace_id = @p_namespace_id) AS hi
) b;

-- Both windows read ix_lanes_namespace forward, this namespace's lanes alone in id order: from the scalar start,
-- then up to it.
CREATE TEMP TABLE _repair_window AS
SELECT l.lane_id
FROM {{schema}}.lanes l
WHERE
    l.namespace_id = @p_namespace_id
    AND l.lane_id >= (SELECT s.start_id FROM temp._repair_start s)
ORDER BY l.lane_id
LIMIT 1000;

INSERT INTO temp._repair_window (lane_id)
SELECT l.lane_id
FROM {{schema}}.lanes l
WHERE
    l.namespace_id = @p_namespace_id
    AND l.lane_id < (SELECT s.start_id FROM temp._repair_start s)
ORDER BY l.lane_id
LIMIT (SELECT 1000 - COUNT(*) FROM temp._repair_window);

CREATE TEMP TABLE _repair_lanes AS
SELECT h.job_id
FROM (
    SELECT
        w.rowid AS ord,
        (
            SELECT m.job_id
            FROM {{schema}}.jobs_state m
            WHERE
                m.lane_id = w.lane_id
                AND m.lane_id IS NOT NULL
                AND m.job_status_code IN (
                    10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                    30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                )
            ORDER BY m.lane_position
            LIMIT 1
        ) AS job_id
    FROM temp._repair_window w
) h
INNER JOIN {{schema}}.jobs_state r ON r.job_id = h.job_id
WHERE
    r.job_status_code = 15 /* JobStatus.Blocked */
    AND NOT EXISTS (
        SELECT 1
        FROM {{schema}}.jobs_state o
        WHERE
            o.lane_id = r.lane_id
            AND o.lane_id IS NOT NULL
            AND o.job_status_code IN (
                10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */,
                50 /* JobStatus.Executing */
            )
    )
ORDER BY h.ord
LIMIT 100;

DROP TABLE IF EXISTS temp._reclaim_jobs;

CREATE TEMP TABLE _reclaim_jobs AS
SELECT
    s.job_id,
    s.parent_job_id,
    s.job_ref,
    s.worker_id,
    s.released,
    s.wait_resolved,
    s.new_failure_count,
    -- Budget-neutral for a resolved wait: the surviving path would have ended this attempt at no cost, so the job
    -- goes back to Suspended on the same past deadline, unclaimed and uncharged, and the replay lands whatever
    -- outcome the waiting overload chooses.
    CASE
        WHEN s.wait_resolved = 1 THEN 20 /* JobStatus.Suspended */
        WHEN s.new_failure_count >= s.max_attempts THEN CASE WHEN s.is_slot = 1 THEN 40 /* JobStatus.Idle */ ELSE 200 /* JobStatus.Failed */ END
        ELSE 10 /* JobStatus.Ready */ END AS to_status
FROM (
    SELECT
        r.job_id,
        j.parent_job_id,
        j.job_ref,
        r.leased_by_worker_id AS worker_id,
        -- A worker the starting host released because its process had ended; a pass of the heartbeat names none.
        CASE WHEN r.leased_by_worker_id IN (SELECT g.value FROM json_each(@p_worker_ids) g) THEN 1 ELSE 0 END AS released,
        -- Saturates at 32767, the ceiling WorkerFinalizer.FailureCountCeiling names; registration caps MaxAttempts
        -- there.
        CASE WHEN r.failure_count >= 32767 THEN 32767 ELSE r.failure_count + 1 END AS new_failure_count,
        jd.max_attempts_effective AS max_attempts,
        -- The job was parked on THIS checkpoint: the suspend copied its due into next_run_at_utc, so the equality names
        -- the wait this attempt woke for, and an unbounded wait (NULL due) matches nothing. Expired by this attempt: a
        -- later one replays past it and is charged.
        CASE WHEN EXISTS (
            SELECT 1
            FROM {{schema}}.checkpoints c
            WHERE
                c.job_id = r.job_id
                AND c.checkpoint_kind_code IN (20 /* CheckpointKind.Signal */, 50 /* CheckpointKind.Child */)
                AND c.checkpoint_status_code = 150 /* CheckpointStatus.Expired */
                AND c.due_at_utc = r.next_run_at_utc
                AND c.execution_number = r.execution_number
        ) THEN 1 ELSE 0 END AS wait_resolved,
        -- A slot's spent budget returns it to Idle with its firing settled Failed, never to Failed itself.
        CASE WHEN j.job_kind_code = 20 /* JobKind.Permanent */ THEN 1 ELSE 0 END AS is_slot
    FROM {{schema}}.jobs_state r
    INNER JOIN {{schema}}.jobs j ON j.job_id = r.job_id
    INNER JOIN {{schema}}.definitions jd ON jd.definition_id = j.definition_id
    WHERE
        r.job_status_code = 50 /* JobStatus.Executing */
        -- ix_jobs_state_worker_inflight's filter restated: a partial index serves only a query that states it.
        AND r.leased_by_worker_id IS NOT NULL
        AND r.lease_expires_at_utc < {{now}}
        AND r.namespace_id = @p_namespace_id
        AND (r.leased_by_worker_id, r.job_id) > (@p_after_worker_id, @p_after_job_id)
    -- At most one batch of stuck rows a call, in the in-flight index's order after the cursor
    -- (ReclaimStuckJobsCommand.BatchSize).
    ORDER BY r.leased_by_worker_id, r.job_id
    LIMIT @p_batch_size
) s;

/* Each worker a stuck row names is stamped as its Orphaned event is written, so the purge keeps it while that
   event lasts. */
/* The stamp is that event's instant. */
UPDATE {{schema}}.workers
SET
    modified_at_utc = {{now}},
    version = version + 1
WHERE worker_id IN (SELECT rj.worker_id FROM temp._reclaim_jobs rj);

UPDATE {{schema}}.jobs_state
SET
    job_status_code = 10 /* JobStatus.Ready */,
    next_run_at_utc = MAX(next_run_at_utc, {{now}}),
    modified_at_utc = {{now}},
    version = version + 1
WHERE job_id IN (SELECT rl.job_id FROM temp._repair_lanes rl);

INSERT INTO {{schema}}.events (
    event_code,
    created_at_utc,
    namespace_id,
    entity_code,
    entity_id,
    definition_id,
    tenant_id,
    lineage_root_job_id,
    execution_number,
    event_message,
    details_format_id,
    details)
SELECT
    20 /* EventCode.JobResumed */,
    {{now}},
    j.namespace_id,
    4 /* EntityKind.Job */,
    j.job_id,
    j.definition_id,
    j.tenant_id,
    COALESCE(j.lineage_root_job_id, j.job_id),
    r.execution_number,
    'Lane had no live head; crash recovery released its lowest Blocked member.',
    1 /* JobPayloadFormat.Json */,
    CAST('{"reason":"lane-repaired"}' AS BLOB)
FROM {{schema}}.jobs j
INNER JOIN {{schema}}.jobs_state r ON r.job_id = j.job_id
INNER JOIN temp._repair_lanes rl ON rl.job_id = j.job_id;

UPDATE {{schema}}.jobs_state
SET
    job_status_code = rj.to_status,
    failure_count = CASE WHEN rj.wait_resolved = 1
        THEN {{schema}}_jobs_state.failure_count
        ELSE rj.new_failure_count END,
    next_run_at_utc = CASE
        WHEN rj.to_status = 10 /* JobStatus.Ready */ THEN {{now}}
        WHEN rj.to_status IN (40 /* JobStatus.Idle */, 200 /* JobStatus.Failed */) THEN NULL
        ELSE {{schema}}_jobs_state.next_run_at_utc END,
    leased_by_worker_id = NULL,
    lease_expires_at_utc = NULL,
    retention_until_utc = CASE WHEN rj.to_status = 200 /* JobStatus.Failed */
        THEN {{now}} + (jd.retention_seconds_effective) * 1000
        ELSE {{schema}}_jobs_state.retention_until_utc END,
    modified_at_utc = {{now}},
    version = {{schema}}_jobs_state.version + 1
FROM {{schema}}.jobs j
JOIN {{schema}}.definitions jd ON jd.definition_id = j.definition_id
JOIN temp._reclaim_jobs rj ON rj.job_id = j.job_id
WHERE
    j.job_id = {{schema}}_jobs_state.job_id;

-- An orphaned attempt that spent the budget is the job failing for good; any other lands Ready or back on its
-- wait. Every recording level records it in this transaction, so the projector meets every lease-loss transition
-- it alerts on.
INSERT INTO {{schema}}.events (
    event_code,
    created_at_utc,
    namespace_id,
    entity_code,
    entity_id,
    definition_id,
    tenant_id,
    lineage_root_job_id,
    worker_id,
    execution_number,
    event_message,
    details_format_id,
    details)
SELECT
    CASE WHEN rj.to_status = 200 /* JobStatus.Failed */ THEN 13 /* EventCode.JobFailed */ ELSE 10 /* EventCode.JobExecutionOrphaned */ END,
    {{now}},
    j.namespace_id,
    4 /* EntityKind.Job */,
    j.job_id,
    j.definition_id,
    j.tenant_id,
    COALESCE(j.lineage_root_job_id, j.job_id),
    rj.worker_id,
    r.execution_number,
    CASE
        WHEN rj.wait_resolved = 1 AND rj.released = 1
            THEN 'Worker''s process ended while an expired wait was resolving; re-armed on the same deadline with no attempt charged.'
        WHEN rj.wait_resolved = 1
            THEN 'Worker lease expired while an expired wait was resolving; re-armed on the same deadline with no attempt charged.'
        WHEN rj.released = 1 THEN 'Worker''s process ended; released when this host started.'
        ELSE 'Worker lease expired; reclaimed by crash recovery.' END,
    1 /* JobPayloadFormat.Json */,
    CAST(
        CASE
            WHEN rj.released = 1 THEN
                CASE rj.to_status
                    WHEN 200 /* JobStatus.Failed */ THEN '{"reason":"process-ended"}'
                    WHEN 40 /* JobStatus.Idle */ THEN '{"reason":"process-ended","to":"idle"}'
                    WHEN 20 /* JobStatus.Suspended */ THEN '{"reason":"process-ended","to":"suspended"}'
                    ELSE '{"reason":"process-ended","to":"ready"}'
                END
            ELSE
                CASE rj.to_status
                    WHEN 200 /* JobStatus.Failed */ THEN '{"reason":"lease-expired"}'
                    WHEN 40 /* JobStatus.Idle */ THEN '{"reason":"lease-expired","to":"idle"}'
                    WHEN 20 /* JobStatus.Suspended */ THEN '{"reason":"lease-expired","to":"suspended"}'
                    ELSE '{"reason":"lease-expired","to":"ready"}'
                END
        END AS BLOB
    )
FROM {{schema}}.jobs j
JOIN {{schema}}.jobs_state r ON r.job_id = j.job_id
INNER JOIN temp._reclaim_jobs rj ON rj.job_id = j.job_id;

/* A lost attempt that spent the budget settles the firing Failed: a slot's, which wakes the members parked on
   the slot, or a charged root's, which releases its schedule's capacity. */
/* SQLite's one writer makes the Pending envelopes read here the rows the update below moves. */
DROP TABLE IF EXISTS temp._reclaim_settled;

CREATE TEMP TABLE _reclaim_settled AS
SELECT rj.job_id, j.schedule_id
FROM temp._reclaim_jobs rj
JOIN {{schema}}.jobs j ON j.job_id = rj.job_id
JOIN {{schema}}.checkpoints cp
    ON cp.job_id = rj.job_id AND cp.checkpoint_kind_code = 60 /* CheckpointKind.Firing */ AND cp.checkpoint_name = 'sys.firing'
WHERE
    cp.checkpoint_status_code = 10 /* CheckpointStatus.Pending */
    AND (rj.to_status = 40 /* JobStatus.Idle */ OR (rj.to_status = 200 /* JobStatus.Failed */ AND j.schedule_id IS NOT NULL));

UPDATE {{schema}}.checkpoints
SET
    checkpoint_status_code = 200 /* CheckpointStatus.Failed */,
    execution_number = NULL,
    modified_at_utc = {{now}},
    version = version + 1
WHERE
    checkpoint_kind_code = 60 /* CheckpointKind.Firing */
    AND checkpoint_name = 'sys.firing'
    AND job_id IN (SELECT s.job_id FROM temp._reclaim_settled s);

/* A lost attempt that spent the budget is a firing that failed for good: the definition's firing failure policy
   applies as it does on a completion, pausing only the owning schedule for a per-occurrence root and the slot's
   schedules for a permanent slot. */
/* On SQLite each schedule is paused once per sweep, the event attributed to the first. */
DROP TABLE IF EXISTS temp._reclaim_policy_paused;

CREATE TEMP TABLE _reclaim_policy_paused AS
SELECT f.schedule_id, f.schedule_name, f.job_id, f.namespace_id, f.definition_id, f.tenant_id, f.lineage_root_job_id,
    f.execution_number
FROM (
    SELECT js.schedule_id, js.schedule_name, j.job_id, j.namespace_id, j.definition_id, j.tenant_id,
        COALESCE(j.lineage_root_job_id, j.job_id) AS lineage_root_job_id, r.execution_number,
        ROW_NUMBER() OVER (PARTITION BY js.schedule_id ORDER BY j.created_at_utc, j.job_id) AS rn
    FROM temp._reclaim_jobs rj
    INNER JOIN {{schema}}.jobs j ON j.job_id = rj.job_id
    INNER JOIN {{schema}}.jobs_state r ON r.job_id = rj.job_id
    INNER JOIN {{schema}}.definitions jd ON jd.definition_id = j.definition_id
    INNER JOIN {{schema}}.schedules js
        ON (j.schedule_id IS NOT NULL AND js.schedule_id = j.schedule_id)
        OR (j.schedule_id IS NULL AND js.job_id = j.job_id)
    WHERE
        (rj.to_status = 40 /* JobStatus.Idle */ OR (rj.to_status = 200 /* JobStatus.Failed */ AND j.schedule_id IS NOT NULL))
        AND jd.firing_failure_policy_code = 20 /* FiringFailurePolicy.Pause */
        AND jd.definition_status_code = 10 /* DefinitionStatus.Active */
        AND js.schedule_status_code = 10 /* ScheduleStatus.Active */
) f
WHERE f.rn = 1;

UPDATE {{schema}}.schedules
SET
    schedule_status_code = 30 /* ScheduleStatus.Paused */,
    paused_until_utc = NULL,
    pause_message = 'Paused by the firing failure policy: the last firing failed for good.',
    modified_at_utc = {{now}},
    version = version + 1
WHERE schedule_id IN (SELECT p.schedule_id FROM temp._reclaim_policy_paused p);

/* One write per schedules_state row folds wakes, capacity release, and the policy's park (which wins over a
   wake). */
UPDATE {{schema}}.schedules_state AS st
SET
    outstanding_count = st.outstanding_count - k.released,
    next_evaluation_at_utc = CASE
        WHEN k.paused = 1 THEN NULL
        WHEN
            (k.slot_wake = 1 AND st.evaluation_status_code IN (20 /* ScheduleEvaluationStatus.WaitingForCapacity */, 50 /* ScheduleEvaluationStatus.JobUnavailable */))
            OR (k.released > 0 AND st.evaluation_status_code = 20 /* ScheduleEvaluationStatus.WaitingForCapacity */)
            THEN {{now}}
        ELSE st.next_evaluation_at_utc
    END,
    evaluation_status_code = CASE
        WHEN
            (k.slot_wake = 1 AND st.evaluation_status_code IN (20 /* ScheduleEvaluationStatus.WaitingForCapacity */, 50 /* ScheduleEvaluationStatus.JobUnavailable */))
            OR (k.released > 0 AND st.evaluation_status_code = 20 /* ScheduleEvaluationStatus.WaitingForCapacity */)
            THEN 10 /* ScheduleEvaluationStatus.Scheduled */
        ELSE st.evaluation_status_code
    END,
    modified_at_utc = {{now}},
    version = st.version + 1
FROM (
    SELECT u.schedule_id, SUM(u.released) AS released, MAX(u.paused) AS paused, MAX(u.slot_wake) AS slot_wake
    FROM (
        SELECT js.schedule_id, 0 AS released, 0 AS paused, 1 AS slot_wake
        FROM temp._reclaim_jobs rj
        INNER JOIN {{schema}}.schedules js ON js.job_id = rj.job_id
        WHERE rj.to_status = 40 /* JobStatus.Idle */
        UNION ALL
        SELECT s.schedule_id, 1, 0, 0
        FROM temp._reclaim_settled s
        WHERE s.schedule_id IS NOT NULL
        UNION ALL
        SELECT p.schedule_id, 0, 1, 0
        FROM temp._reclaim_policy_paused p
    ) u
    GROUP BY u.schedule_id
) k
WHERE
    st.schedule_id = k.schedule_id
    AND (
        k.released > 0
        OR k.paused = 1
        OR (k.slot_wake = 1 AND st.evaluation_status_code IN (20 /* ScheduleEvaluationStatus.WaitingForCapacity */, 50 /* ScheduleEvaluationStatus.JobUnavailable */))
    );

INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id, entity_code, entity_id,
    definition_id, tenant_id, lineage_root_job_id, execution_number, event_message, details_format_id, details)
SELECT
    37 /* EventCode.SchedulePaused */, {{now}}, p.namespace_id, 4 /* EntityKind.Job */, p.job_id,
    p.definition_id, p.tenant_id, p.lineage_root_job_id, p.execution_number, 'Paused by the firing failure policy: the last firing failed for good.',
    1 /* JobPayloadFormat.Json */, CAST('{"schedule":"' || p.schedule_name || '","reason":"firing-failed"}' AS BLOB)
FROM temp._reclaim_policy_paused p;

-- A head reclaimed to Failed hands its lane to the first unfinished member by position when that member is
-- Blocked and no member runs; a head re-armed Ready keeps its lane.
UPDATE {{schema}}.jobs_state
SET
    job_status_code = 10 /* JobStatus.Ready */,
    next_run_at_utc = MAX(next_run_at_utc, {{now}}),
    modified_at_utc = {{now}},
    version = version + 1
WHERE
    job_status_code = 15 /* JobStatus.Blocked */
    AND NOT EXISTS (
        SELECT 1
        FROM {{schema}}.jobs_state o
        WHERE
            o.lane_id = {{schema}}_jobs_state.lane_id
            AND o.lane_id IS NOT NULL
            AND o.job_status_code IN (
                10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */,
                50 /* JobStatus.Executing */
            )
    )
    AND job_id IN (
        SELECT (
            SELECT m.job_id
            FROM {{schema}}.jobs_state m
            WHERE
                m.lane_id = f.lane_id
                AND m.lane_id IS NOT NULL
                AND m.job_status_code IN (
                    10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                    30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                )
            ORDER BY m.lane_position
            LIMIT 1
        )
        FROM {{schema}}.jobs_state f
        JOIN temp._reclaim_jobs rj ON rj.job_id = f.job_id
        WHERE
            f.lane_id IS NOT NULL
            AND f.job_status_code = 200 /* JobStatus.Failed */
    );

SELECT rj.job_id, rj.to_status, rj.parent_job_id, rj.job_ref, 0 AS lane_repaired, NULL AS after_worker_id
FROM temp._reclaim_jobs rj
UNION ALL
SELECT
    rl.job_id, 10 /* JobStatus.Ready */ AS to_status, NULL AS parent_job_id, NULL AS job_ref, 1 AS lane_repaired,
    NULL AS after_worker_id
FROM temp._repair_lanes rl
UNION ALL
-- A full batch answers the last row it read, its job and its worker, so the next call reads on past it.
SELECT b.job_id, NULL AS to_status, NULL AS parent_job_id, NULL AS job_ref, 0 AS lane_repaired, b.worker_id AS after_worker_id
FROM (SELECT rj.job_id, rj.worker_id FROM temp._reclaim_jobs rj ORDER BY rj.worker_id DESC, rj.job_id DESC LIMIT 1) b
WHERE (SELECT COUNT(*) FROM temp._reclaim_jobs) = @p_batch_size;
