/* Lock order: the lane, then the job's rows (docs/sql-internals.md, "Lane lock order"). lane_id never changes,
   so the unlocked read that finds it is safe. */
/* One batch, one transaction; only the final SELECT selects a column. The lane and the jobs row are written back
   as locked (same doc, "A read after a lock"). */
WITH cancel_job_lock AS (
    SELECT l.lane_id
    FROM {{schema}}.lanes l
    WHERE l.lane_id = (SELECT r.lane_id FROM {{schema}}.jobs_state r WHERE r.job_id = @p_job_id)
    FOR UPDATE
)
UPDATE {{schema}}.lanes l
SET last_position = l.last_position
FROM cancel_job_lock k
WHERE l.lane_id = k.lane_id;

/* Both of the job's rows: an enqueue of a child from outside a handler holds the jobs row, so the cancel waits
   for that transaction and its walk finds the child (docs/sql-internals.md, "A read after a lock"). */
/* The state row is read as the lock found it, for the statements after this batch writes it, and in the locking
   statement: a job its lock did not find stays NotFound, even when its enqueue commits before the next
   statement. */
/* The jobs row: FOR NO KEY UPDATE, the lock a foreign-key check passes (docs/sql-internals.md, "Job lock order"). */
WITH cancel_job_lock AS (
    SELECT
        j.job_id, r.job_status_code AS from_status, r.version AS from_version, r.lane_id, r.execution_number,
        r.leased_by_worker_id AS worker_id,
        (@p_expected_version IS NULL OR r.version = @p_expected_version)
        AND r.job_status_code IN (
            40 /* JobStatus.Idle */, 30 /* JobStatus.Paused */, 20 /* JobStatus.Suspended */, 10 /* JobStatus.Ready */,
            15 /* JobStatus.Blocked */, 50 /* JobStatus.Executing */
        ) AS applied
    FROM {{schema}}.jobs_state r
    JOIN {{schema}}.jobs j ON j.job_id = r.job_id
    WHERE r.job_id = @p_job_id
    FOR UPDATE OF r FOR NO KEY UPDATE OF j
),
written AS (
    UPDATE {{schema}}.jobs j
    SET event_recording_code = j.event_recording_code
    FROM cancel_job_lock k
    WHERE j.job_id = k.job_id AND k.applied
    RETURNING 1
)
SELECT
FROM set_config('acta.cancel_job_decision', COALESCE((SELECT json_agg(k)::text FROM cancel_job_lock k), '[]'), true);

/* A cancel an ancestor's expired child wait makes lands only while that attempt holds the ancestor's row
   (docs/sql-internals.md, "Execution fence"). An operator's or the engine's cancel carries no fence. */
/* A descendant walk cancels only while its root is still Cancelled: a child the root enqueued after a restart
   commits after that restart, so a walk that finds the child finds the root moved too. */
/* The ancestor's row and the root's are read unlocked, once this job's rows are locked. */
SELECT
FROM set_config('acta.cancel_job_refusal', CASE
    WHEN @p_fence_job_id IS NOT NULL AND NOT EXISTS (
        SELECT 1
        FROM {{schema}}.jobs_state fr
        WHERE
            fr.job_id = @p_fence_job_id
            AND fr.job_status_code = 50 /* JobStatus.Executing */
            AND fr.execution_number = @p_fence_execution_number
            AND fr.leased_by_worker_id = @p_fence_worker_id
    ) THEN 'fenced'
    WHEN @p_walk_root_job_id IS NOT NULL AND NOT EXISTS (
        SELECT 1
        FROM {{schema}}.jobs_state wr
        WHERE wr.job_id = @p_walk_root_job_id AND wr.job_status_code = 220 /* JobStatus.Cancelled */
    ) THEN 'walk-ended'
    ELSE ''
END, true);

DO $$
BEGIN
    IF current_setting('acta.cancel_job_refusal') = 'fenced' THEN
        RAISE EXCEPTION 'ACTA:EXECUTION_FENCED:cancel_job: the awaiting job is no longer executing this attempt.' USING ERRCODE = 'P0001';
    END IF;
    IF current_setting('acta.cancel_job_refusal') = 'walk-ended' THEN
        RAISE EXCEPTION 'ACTA:CANCEL_WALK_ENDED:cancel_job: the walk''s root is no longer cancelled.' USING ERRCODE = 'P0001';
    END IF;
END
$$;

UPDATE {{schema}}.jobs_state AS r
SET
    job_status_code = 220 /* JobStatus.Cancelled */,
    next_run_at_utc = NULL,
    leased_by_worker_id = NULL,
    lease_expires_at_utc = NULL,
    retention_until_utc = now() + jd.retention_seconds_effective * INTERVAL '1 second',
    modified_at_utc = now(),
    version = r.version + 1
FROM json_to_recordset(current_setting('acta.cancel_job_decision')::json) AS s (applied BOOLEAN)
JOIN {{schema}}.jobs j ON j.job_id = @p_job_id
JOIN {{schema}}.definitions jd ON jd.definition_id = j.definition_id
WHERE r.job_id = @p_job_id AND s.applied;

-- A cancelled job's outstanding firing settles with it; a running attempt's completion then finds the row moved
-- and settles nothing twice.
WITH settled AS (
    UPDATE {{schema}}.checkpoints cp
    SET
        checkpoint_status_code = 220 /* CheckpointStatus.Cancelled */,
        execution_number = NULL,
        modified_at_utc = now(),
        version = cp.version + 1
    FROM json_to_recordset(current_setting('acta.cancel_job_decision')::json) AS s (applied BOOLEAN)
    WHERE
        s.applied
        AND cp.job_id = @p_job_id
        AND cp.checkpoint_kind_code = 60 /* CheckpointKind.Firing */
        AND cp.checkpoint_name = 'sys.firing'
        AND cp.checkpoint_status_code = 10 /* CheckpointStatus.Pending */
    RETURNING cp.job_id
)
-- A charged root releases its schedule's capacity for the envelope settled above, and wakes the schedule when it
-- waited for it.
UPDATE {{schema}}.schedules_state st
SET
    outstanding_count = st.outstanding_count - 1,
    next_evaluation_at_utc = CASE
        WHEN st.evaluation_status_code = 20 /* ScheduleEvaluationStatus.WaitingForCapacity */ THEN now()
        ELSE st.next_evaluation_at_utc
    END,
    evaluation_status_code = CASE
        WHEN st.evaluation_status_code = 20 /* ScheduleEvaluationStatus.WaitingForCapacity */ THEN 10 /* ScheduleEvaluationStatus.Scheduled */
        ELSE st.evaluation_status_code
    END,
    modified_at_utc = now(),
    version = st.version + 1
FROM settled x
INNER JOIN {{schema}}.jobs j ON j.job_id = x.job_id
WHERE st.schedule_id = j.schedule_id;

/* A cancelled head hands its lane to the next member; a cancelled Blocked follower leaves the head where it is,
   which the promotion reads for itself. */
/* A restarted member can wait Blocked below a running one, so the first unfinished member is promoted only while
   no member runs (docs/sql-internals.md, "Lane lock order"). */
WITH promoted AS (
    UPDATE {{schema}}.jobs_state pr
    SET
        job_status_code = 10 /* JobStatus.Ready */,
        next_run_at_utc = GREATEST(pr.next_run_at_utc, now()),
        modified_at_utc = now(),
        version = pr.version + 1
    FROM json_to_recordset(current_setting('acta.cancel_job_decision')::json) AS s (lane_id BIGINT, applied BOOLEAN)
    WHERE
        s.applied
        AND s.lane_id IS NOT NULL
        AND pr.job_status_code = 15 /* JobStatus.Blocked */
        AND pr.job_id = (
            SELECT m.job_id
            FROM {{schema}}.jobs_state m
            WHERE
                m.lane_id = s.lane_id
                AND m.lane_id IS NOT NULL
                AND m.job_status_code IN (
                    10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                    30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                )
            ORDER BY m.lane_position
            LIMIT 1
        )
        AND NOT EXISTS (
            SELECT 1
            FROM {{schema}}.jobs_state o
            WHERE
                o.lane_id = s.lane_id
                AND o.lane_id IS NOT NULL
                AND o.job_status_code IN (
                    10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */,
                    50 /* JobStatus.Executing */
                )
        )
    RETURNING pr.job_id
)
SELECT
FROM set_config('acta.cancel_job_promoted', (EXISTS (SELECT 1 FROM promoted))::text, true);

-- An executing job's attempt yields first, then the job is cancelled; the cancel's sentence is on the job's
-- event alone. The attempt's details lead with its outcome, then the cancel's own: the writer's payload is a
-- compact JSON object, so its members follow the outcome once its opening brace is dropped.
INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id,
    worker_id,
    entity_code, entity_id,
    definition_id, tenant_id, lineage_root_job_id,
    execution_number,
    actor, details_format_id, details
)
SELECT
    12 /* EventCode.JobExecutionYielded */, now(), j.namespace_id,
    s.worker_id,
    4 /* EntityKind.Job */, @p_job_id,
    j.definition_id, j.tenant_id, COALESCE(j.lineage_root_job_id, j.job_id),
    s.execution_number,
    @p_actor, 1 /* JobPayloadFormat.Json */,
    CASE
        WHEN @p_details IS NULL THEN convert_to('{"outcome":"cancelled"}', 'UTF8')
        ELSE convert_to('{"outcome":"cancelled",', 'UTF8') || substring(@p_details FROM 2)
    END
FROM json_to_recordset(current_setting('acta.cancel_job_decision')::json) AS s (
    from_status SMALLINT, execution_number BIGINT, worker_id INT4, applied BOOLEAN)
JOIN {{schema}}.jobs j ON j.job_id = @p_job_id
WHERE
    s.applied
    AND j.event_recording_code = 20 /* EventRecording.Audit */
    AND s.from_status = 50 /* JobStatus.Executing */;

-- A caller's own cancel is recorded at every level; one an ancestor's cancel or attempt cascades, only at Audit.
INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id,
    entity_code, entity_id,
    definition_id, tenant_id, lineage_root_job_id,
    execution_number,
    event_message, actor, details_format_id, details
)
SELECT
    8 /* EventCode.JobCancelled */, now(), j.namespace_id,
    4 /* EntityKind.Job */, @p_job_id,
    j.definition_id, j.tenant_id, COALESCE(j.lineage_root_job_id, j.job_id),
    s.execution_number,
    @p_event_message, @p_actor, @p_details_format_id, @p_details
FROM json_to_recordset(current_setting('acta.cancel_job_decision')::json) AS s (execution_number BIGINT, applied BOOLEAN)
JOIN {{schema}}.jobs j ON j.job_id = @p_job_id
WHERE
    s.applied
    AND (j.event_recording_code = 20 /* EventRecording.Audit */ OR (@p_fence_job_id IS NULL AND @p_walk_root_job_id IS NULL));

SELECT
    CASE
        WHEN s.from_status IS NULL THEN 2 /* ControlAction.NotFound */
        WHEN @p_expected_version IS NOT NULL AND s.from_version <> @p_expected_version THEN 5 /* ControlAction.VersionConflict */
        -- A cancel of a job already cancelled writes nothing, as a repeat raise does not.
        WHEN s.from_status = 220 /* JobStatus.Cancelled */ THEN 6 /* ControlAction.AlreadyInState */
        WHEN NOT s.applied THEN 3 /* ControlAction.Rejected */
        ELSE 1 /* ControlAction.Applied */
    END::SMALLINT AS action,
    CASE WHEN s.applied THEN 220 /* JobStatus.Cancelled */ ELSE s.from_status END::SMALLINT AS status,
    j.parent_job_id,
    j.job_ref,
    CASE WHEN s.applied THEN s.from_version + 1 ELSE s.from_version END AS version,
    CASE WHEN current_setting('acta.cancel_job_promoted')::BOOLEAN THEN 1 ELSE 0 END::SMALLINT AS lane_promoted
FROM (SELECT 1) one
LEFT JOIN json_to_recordset(current_setting('acta.cancel_job_decision')::json) AS s (
    from_status SMALLINT, from_version BIGINT, applied BOOLEAN) ON true
LEFT JOIN {{schema}}.jobs j ON j.job_id = @p_job_id AND s.from_status IS NOT NULL;
