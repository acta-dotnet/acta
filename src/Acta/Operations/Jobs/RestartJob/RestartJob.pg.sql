/* Lock order: the lane, then the job's rows (docs/sql-internals.md, "Lane lock order"). lane_id never changes,
   so the unlocked read that finds it is safe. */
/* One batch, one transaction; only the final SELECT selects a column. The parent's latch comes after the job's
   rows, the order a landing child takes. The lane is written back as locked (same doc, "A read after a lock"). */
WITH restart_job_lock AS (
    SELECT l.lane_id
    FROM {{schema}}.lanes l
    WHERE l.lane_id = (SELECT r.lane_id FROM {{schema}}.jobs_state r WHERE r.job_id = @p_job_id)
    FOR UPDATE
)
UPDATE {{schema}}.lanes l
SET last_position = l.last_position
FROM restart_job_lock k
WHERE l.lane_id = k.lane_id;

-- The lock hands the job's id on rather than a later statement finding the job again, so a job the lock did not find
-- stays NotFound even when its enqueue commits in between.
SELECT
FROM set_config('acta.restart_job_target', ARRAY(
    SELECT restart_job_lock.job_id
    FROM (
        SELECT r.job_id
        FROM {{schema}}.jobs_state r
        JOIN {{schema}}.jobs j ON j.job_id = r.job_id
        JOIN {{schema}}.definitions d ON d.definition_id = j.definition_id
        WHERE r.job_id = @p_job_id
        FOR UPDATE OF r
    ) restart_job_lock
)::TEXT, true);

/* A finished charged root's schedule state row is locked in a statement of its own, so the decision reads the
   schedule and its definition as the row's holder left them (docs/sql-internals.md, "A read after a lock"). */
SELECT
FROM (
    SELECT st.schedule_id
    FROM {{schema}}.schedules_state st
    WHERE st.schedule_id = (
        SELECT j.schedule_id
        FROM {{schema}}.jobs j
        INNER JOIN {{schema}}.jobs_state r ON r.job_id = j.job_id
        WHERE
            j.job_id = ANY (current_setting('acta.restart_job_target')::BIGINT[])
            AND r.job_status_code IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
    )
    FOR UPDATE OF st
) restart_job_lock;

-- Decided after the locks, so a firing that the job row's holder settled while this restart waited reads settled.
WITH RECURSIVE
ancestors AS (
    SELECT a.job_id, a.parent_job_id
    FROM {{schema}}.jobs a
    WHERE a.job_id = (SELECT x.parent_job_id FROM {{schema}}.jobs x WHERE x.job_id = @p_job_id)
    UNION ALL
    SELECT a.job_id, a.parent_job_id
    FROM {{schema}}.jobs a
    INNER JOIN ancestors c ON a.job_id = c.parent_job_id
),
descendants AS (
    SELECT d.job_id
    FROM {{schema}}.jobs d
    WHERE d.parent_job_id = @p_job_id
    UNION ALL
    SELECT d.job_id
    FROM {{schema}}.jobs d
    INNER JOIN descendants c ON d.parent_job_id = c.job_id
),
lineage AS (
    SELECT a.job_id FROM ancestors a
    UNION ALL
    SELECT d.job_id FROM descendants d
),
found AS (
    SELECT
        r.job_status_code AS from_status, r.version AS from_version, j.parent_job_id,
        'sys.child.' || replace(j.job_ref::text, '-', '') AS latch_name, j.namespace_id, COALESCE(j.lineage_root_job_id, j.job_id) AS lineage_root_job_id,
        j.definition_id, j.tenant_id, r.execution_number, j.schedule_id,
        -- A finished charged root runs again as a new firing of its schedule, charged to it again.
        j.schedule_id IS NOT NULL
            AND r.job_status_code IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
            AS recharge,
        CASE
            WHEN @p_expected_version IS NOT NULL AND r.version <> @p_expected_version THEN 5 /* ControlAction.VersionConflict */
            WHEN r.job_status_code = 50 /* JobStatus.Executing */ THEN 3 /* ControlAction.Rejected */
            -- A job past its Strict deadline would be cancelled again at admission, so it is not restarted: a new job is.
            WHEN j.job_kind_code <> 20 /* JobKind.Permanent */
                AND d.deadline_behavior_code_effective = 10 /* DeadlineBehavior.Strict */
                AND d.deadline_seconds_effective > 0
                AND j.created_at_utc + d.deadline_seconds_effective * INTERVAL '1 second' <= now()
                THEN 3 /* ControlAction.Rejected */
            -- A slot whose firing is still outstanding is not restarted around it; one with none restarts Idle, for admission.
            WHEN j.job_kind_code = 20 /* JobKind.Permanent */ AND EXISTS (
                SELECT 1
                FROM {{schema}}.checkpoints cp
                WHERE cp.job_id = j.job_id AND cp.checkpoint_kind_code = 60 /* CheckpointKind.Firing */
                    AND cp.checkpoint_name = 'sys.firing' AND cp.checkpoint_status_code = 10 /* CheckpointStatus.Pending */
            ) THEN 3 /* ControlAction.Rejected */
            -- A finished laned job is not reactivated while an unfinished ancestor or descendant sits in its lane, the state
            -- the enqueue ancestor guard refuses (docs/sql-internals.md, "Lane lock order").
            WHEN r.lane_id IS NOT NULL
                AND r.job_status_code IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
                AND EXISTS (
                    SELECT 1
                    FROM lineage c
                    INNER JOIN {{schema}}.jobs_state lr ON lr.job_id = c.job_id
                    WHERE
                        lr.lane_id = r.lane_id
                        AND lr.job_status_code IN (
                            10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                            30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                        )
                )
                THEN 3 /* ControlAction.Rejected */
            ELSE 1 /* ControlAction.Applied */
        END AS action,
        CASE
            -- A laned job restarts Blocked while another member runs, or when it was not running and an older member is
            -- unfinished (docs/sql-internals.md, "Lane lock order").
            WHEN r.lane_id IS NOT NULL AND EXISTS (
                SELECT 1
                FROM {{schema}}.jobs_state o
                WHERE
                    o.lane_id = r.lane_id
                    AND o.lane_id IS NOT NULL
                    AND o.job_status_code IN (
                        10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                        30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                    )
                    AND o.job_id <> @p_job_id
                    AND (
                        o.job_status_code IN (
                            10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */,
                            50 /* JobStatus.Executing */
                        )
                        OR (
                            r.job_status_code NOT IN (10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */)
                            AND o.lane_position < r.lane_position
                        )
                    )
            ) THEN 15 /* JobStatus.Blocked */
            WHEN j.job_kind_code = 20 /* JobKind.Permanent */ THEN 40 /* JobStatus.Idle */
            ELSE 10 /* JobStatus.Ready */
        END AS to_status
    FROM {{schema}}.jobs_state r
    JOIN {{schema}}.jobs j ON j.job_id = r.job_id
    JOIN {{schema}}.definitions d ON d.definition_id = j.definition_id
    WHERE r.job_id = ANY (current_setting('acta.restart_job_target')::BIGINT[])
)
SELECT
FROM set_config('acta.restart_job_decision', COALESCE((
    SELECT json_agg(x)::text
    FROM (
        SELECT
            s.from_status, s.from_version, s.parent_job_id, s.latch_name, s.namespace_id, s.lineage_root_job_id,
            s.definition_id, s.tenant_id, s.execution_number, s.schedule_id, s.recharge, s.to_status,
            CASE
                /* A charged root is re-charged only while its schedule is live and below MaxOutstanding; otherwise the
                   restart is Rejected. */
                WHEN s.recharge AND s.action = 1 /* ControlAction.Applied */ AND NOT EXISTS (
                    SELECT 1
                    FROM {{schema}}.schedules_state st
                    INNER JOIN {{schema}}.schedules js ON js.schedule_id = st.schedule_id
                    INNER JOIN {{schema}}.definitions d ON d.definition_id = js.definition_id
                    WHERE
                        st.schedule_id = s.schedule_id
                        AND js.schedule_status_code <> 240 /* ScheduleStatus.Orphaned */
                        AND d.definition_status_code <> 240 /* DefinitionStatus.Retired */
                        AND st.outstanding_count < js.max_outstanding
                ) THEN 3 /* ControlAction.Rejected */
                ELSE s.action
            END AS action
        FROM found s
    ) x
), '[]'), true);

-- A restart reopens the signal wait whose timeout ended the job: its last execution ended with reason wait-timed-out, and
-- the event's details name the signal. A timeout the handler went past ended nothing, so its expiry stays.
DELETE FROM {{schema}}.checkpoints e
USING json_to_recordset(current_setting('acta.restart_job_decision')::json) AS s (from_status SMALLINT, action SMALLINT)
WHERE
    s.action = 1 /* ControlAction.Applied */
    AND s.from_status IN (200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
    AND e.job_id = @p_job_id
    AND e.checkpoint_kind_code = 20 /* CheckpointKind.Signal */
    AND e.checkpoint_status_code = 150 /* CheckpointStatus.Expired */
    AND e.checkpoint_name = (
        SELECT convert_from(f.details, 'UTF8')::jsonb ->> 'signal'
        FROM {{schema}}.events f
        JOIN {{schema}}.jobs_state r ON r.job_id = f.entity_id
        WHERE
            f.entity_code = 4 /* EntityKind.Job */
            AND f.entity_id = @p_job_id
            AND f.event_code IN (13 /* EventCode.JobFailed */, 8 /* EventCode.JobCancelled */)
            AND f.execution_number = r.execution_number
            -- Details of another format are not JSON, and reading them as JSON would fail the restart.
            AND CASE
                WHEN f.details_format_id = 1 /* JobPayloadFormat.Json */ THEN convert_from(f.details, 'UTF8')::jsonb ->> 'reason'
            END = 'wait-timed-out'
        ORDER BY f.created_at_utc DESC, f.event_id DESC
        LIMIT 1
    );

-- A re-charged root's settled envelope is outstanding again, and takes its schedule's capacity once.
WITH recharged AS (
    UPDATE {{schema}}.checkpoints cp
    SET
        checkpoint_status_code = 10 /* CheckpointStatus.Pending */,
        execution_number = NULL,
        modified_at_utc = now(),
        version = cp.version + 1
    FROM json_to_recordset(current_setting('acta.restart_job_decision')::json) AS s (
        schedule_id INT4, recharge BOOLEAN, action SMALLINT)
    WHERE
        cp.job_id = @p_job_id
        AND cp.checkpoint_kind_code = 60 /* CheckpointKind.Firing */
        AND cp.checkpoint_name = 'sys.firing'
        AND cp.checkpoint_status_code IN (
            100 /* CheckpointStatus.Succeeded */, 200 /* CheckpointStatus.Failed */, 220 /* CheckpointStatus.Cancelled */
        )
        AND s.recharge
        AND s.action = 1 /* ControlAction.Applied */
    RETURNING s.schedule_id
)
UPDATE {{schema}}.schedules_state st
SET
    outstanding_count = st.outstanding_count + 1,
    modified_at_utc = now(),
    version = st.version + 1
FROM recharged x
WHERE st.schedule_id = x.schedule_id;

UPDATE {{schema}}.jobs_state AS r
SET
    job_status_code = s.to_status,
    failure_count = 0,
    next_run_at_utc = CASE WHEN s.to_status = 40 /* JobStatus.Idle */ THEN NULL ELSE COALESCE(@p_next_run_at_utc, now()) END,
    leased_by_worker_id = NULL,
    lease_expires_at_utc = NULL,
    retention_until_utc = NULL,
    result_format_id = 0 /* JobPayloadFormat.None */,
    result = NULL,
    modified_at_utc = now(),
    version = r.version + 1
FROM json_to_recordset(current_setting('acta.restart_job_decision')::json) AS s (action SMALLINT, to_status SMALLINT)
WHERE r.job_id = @p_job_id AND s.action = 1 /* ControlAction.Applied */;

-- The parent's latch on this job, locked by key whatever its status: an update skips a latch its snapshot reads as pending,
-- which would pass a raise that holds it and is writing an outcome the restart takes back. Locked, the update below sees it.
SELECT
FROM (
    SELECT c.job_id
    FROM {{schema}}.checkpoints c
    INNER JOIN json_to_recordset(current_setting('acta.restart_job_decision')::json) AS s (
        parent_job_id BIGINT, latch_name VARCHAR(128), action SMALLINT) ON c.job_id = s.parent_job_id
    WHERE
        s.action = 1 /* ControlAction.Applied */
        AND c.checkpoint_kind_code = 50 /* CheckpointKind.Child */
        AND c.checkpoint_name = s.latch_name
    FOR UPDATE OF c
) restart_job_lock;

-- The restart takes back the outcome the parent's latch on this job holds, so the latch goes back to pending: the
-- parent's next replay waits for this job to land again instead of reading a result the restart cleared.
UPDATE {{schema}}.checkpoints c
SET
    checkpoint_status_code = 10 /* CheckpointStatus.Pending */,
    value_format_id = 0 /* JobPayloadFormat.None */,
    value = NULL,
    execution_number = NULL,
    modified_at_utc = now(),
    version = c.version + 1
FROM json_to_recordset(current_setting('acta.restart_job_decision')::json) AS s (
    parent_job_id BIGINT, latch_name VARCHAR(128), action SMALLINT)
WHERE
    s.action = 1 /* ControlAction.Applied */
    AND c.job_id = s.parent_job_id
    AND c.checkpoint_kind_code = 50 /* CheckpointKind.Child */
    AND c.checkpoint_name = s.latch_name
    AND c.checkpoint_status_code = 110 /* CheckpointStatus.Set */;

-- The members parked on the slot evaluate again now that it is Idle.
UPDATE {{schema}}.schedules_state st
SET
    next_evaluation_at_utc = now(),
    evaluation_status_code = 10 /* ScheduleEvaluationStatus.Scheduled */,
    modified_at_utc = now(),
    version = st.version + 1
FROM {{schema}}.schedules js
JOIN json_to_recordset(current_setting('acta.restart_job_decision')::json) AS s (action SMALLINT, to_status SMALLINT) ON true
WHERE
    st.schedule_id = js.schedule_id
    AND js.job_id = @p_job_id
    AND s.action = 1 /* ControlAction.Applied */
    AND s.to_status = 40 /* JobStatus.Idle */
    AND st.evaluation_status_code IN (20 /* ScheduleEvaluationStatus.WaitingForCapacity */, 50 /* ScheduleEvaluationStatus.JobUnavailable */);

-- A failed at-most-once step, whose body threw, runs again on the operator's say-so; an interrupted one stays,
-- since only someone who reconciled its outcome can say it may run again.
DELETE FROM {{schema}}.steps st
WHERE
    st.job_id = @p_job_id
    AND st.step_status_code = 200 /* StepStatus.Failed */
    AND EXISTS (
        SELECT 1
        FROM json_to_recordset(current_setting('acta.restart_job_decision')::json) AS s (action SMALLINT)
        WHERE s.action = 1 /* ControlAction.Applied */
    );

INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id,
    entity_code, entity_id,
    definition_id, tenant_id, lineage_root_job_id,
    execution_number,
    event_message, actor, details_format_id, details
)
SELECT
    19 /* EventCode.JobRestarted */, now(), s.namespace_id,
    4 /* EntityKind.Job */, @p_job_id,
    s.definition_id, s.tenant_id, s.lineage_root_job_id,
    s.execution_number,
    @p_event_message, @p_actor, @p_details_format_id, @p_details
FROM json_to_recordset(current_setting('acta.restart_job_decision')::json) AS s (
    namespace_id INT4, lineage_root_job_id BIGINT, definition_id INT4, tenant_id INT4, execution_number BIGINT, action SMALLINT)
WHERE s.action = 1 /* ControlAction.Applied */;

SELECT
    COALESCE(s.action, 2 /* ControlAction.NotFound */)::SMALLINT AS action,
    CASE WHEN s.action = 1 /* ControlAction.Applied */ THEN s.to_status ELSE s.from_status END AS status,
    CASE WHEN s.action = 1 /* ControlAction.Applied */ THEN s.from_version + 1 ELSE s.from_version END AS version
FROM (SELECT 1) one
LEFT JOIN json_to_recordset(current_setting('acta.restart_job_decision')::json) AS s (
    from_status SMALLINT, from_version BIGINT, action SMALLINT, to_status SMALLINT) ON true;
