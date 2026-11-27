-- One batch, one implicit transaction; only the final SELECT returns rows. Lock order: the lane, then the job's rows, then
-- its parent's latch (docs/sql-internals.md, "Lane lock order"), the order a landing child takes; lane_id never changes,
-- so the unlocked read that finds it is safe.
DROP TABLE IF EXISTS pg_temp._restart_job_lane;
DROP TABLE IF EXISTS pg_temp._restart_job_latch;
DROP TABLE IF EXISTS pg_temp._restart_job;
CREATE TEMP TABLE _restart_job_lane (lane_id BIGINT NOT NULL) ON COMMIT DROP;
CREATE TEMP TABLE _restart_job_latch (job_id BIGINT NOT NULL) ON COMMIT DROP;
CREATE TEMP TABLE _restart_job (
    from_status SMALLINT NOT NULL,
    from_version BIGINT NOT NULL,
    lane_id BIGINT,
    lane_position BIGINT,
    parent_job_id BIGINT,
    latch_name VARCHAR(128) NOT NULL,
    namespace_id INT4 NOT NULL,
    lineage_root_job_id BIGINT,
    definition_id INT4 NOT NULL,
    tenant_id INT4,
    execution_number BIGINT NOT NULL,
    action SMALLINT NOT NULL,
    to_status SMALLINT NOT NULL,
    schedule_id INT4,
    recharge BOOLEAN NOT NULL
) ON COMMIT DROP;

INSERT INTO _restart_job_lane (lane_id)
SELECT l.lane_id
FROM {{schema}}.lanes l
WHERE l.lane_id = (SELECT r.lane_id FROM {{schema}}.jobs_state r WHERE r.job_id = @p_job_id)
FOR UPDATE;

INSERT INTO _restart_job (
    from_status, from_version, lane_id, lane_position, parent_job_id, namespace_id, lineage_root_job_id, definition_id, tenant_id,
    latch_name, execution_number, schedule_id, recharge, action, to_status)
SELECT
    r.job_status_code, r.version, r.lane_id, r.lane_position, j.parent_job_id, j.namespace_id, j.lineage_root_job_id, j.definition_id,
    j.tenant_id,
    'sys.child.' || replace(j.job_ref::text, '-', ''),
    r.execution_number,
    j.schedule_id,
    -- A finished charged root runs again as a new firing of its schedule, charged to it again.
    j.schedule_id IS NOT NULL AND r.job_status_code IN (100 /* JobStatusCode.Succeeded */, 200 /* JobStatusCode.Failed */, 220 /* JobStatusCode.Cancelled */),
    CASE
        WHEN @p_expected_version IS NOT NULL AND r.version <> @p_expected_version THEN 5 /* ControlAction.VersionConflict */
        WHEN r.job_status_code = 50 /* JobStatusCode.Executing */ THEN 3 /* ControlAction.Rejected */
        -- A job past its Strict deadline would be cancelled again at admission, so it is not restarted: a new job is.
        WHEN j.job_kind_code <> 20 /* JobKindCode.Permanent */
            AND d.deadline_behavior_code_effective = 10 /* DeadlineBehaviorCode.Strict */
            AND d.deadline_seconds_effective > 0
            AND j.created_at_utc + d.deadline_seconds_effective * INTERVAL '1 second' <= now()
            THEN 3 /* ControlAction.Rejected */
        -- A slot whose firing is still outstanding is not restarted around it; one with none restarts Idle, for admission.
        WHEN j.job_kind_code = 20 /* JobKindCode.Permanent */ AND EXISTS (
            SELECT 1
            FROM {{schema}}.checkpoints cp
            WHERE cp.job_id = j.job_id AND cp.checkpoint_kind_code = 60 /* CheckpointKindCode.Firing */
                AND cp.checkpoint_name = 'sys.firing' AND cp.checkpoint_status_code = 10 /* CheckpointStatusCode.Pending */
        ) THEN 3 /* ControlAction.Rejected */
        ELSE 1 /* ControlAction.Applied */
    END,
    CASE WHEN j.job_kind_code = 20 /* JobKindCode.Permanent */ THEN 40 /* JobStatusCode.Idle */ ELSE 10 /* JobStatusCode.Ready */ END
FROM {{schema}}.jobs_state r
JOIN {{schema}}.jobs j ON j.job_id = r.job_id
JOIN {{schema}}.definitions d ON d.definition_id = j.definition_id
WHERE r.job_id = @p_job_id
FOR UPDATE OF r;

-- A finished laned job is not reactivated while an unfinished ancestor or descendant sits in its lane, the
-- state the enqueue ancestor guard refuses.
UPDATE _restart_job s
SET action = 3 /* ControlAction.Rejected */
WHERE
    s.action = 1 /* ControlAction.Applied */
    AND s.lane_id IS NOT NULL
    AND s.from_status IN (100 /* JobStatusCode.Succeeded */, 200 /* JobStatusCode.Failed */, 220 /* JobStatusCode.Cancelled */)
    AND EXISTS (
        WITH RECURSIVE
        ancestors AS (
            SELECT a.job_id, a.parent_job_id
            FROM {{schema}}.jobs a
            WHERE a.job_id = (SELECT x.parent_job_id FROM _restart_job x)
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
        )
        SELECT 1
        FROM lineage c
        INNER JOIN {{schema}}.jobs_state lr ON lr.job_id = c.job_id
        WHERE
            lr.lane_id = (SELECT x.lane_id FROM _restart_job x)
            AND lr.job_status_code IN (
                10 /* JobStatusCode.Ready */, 15 /* JobStatusCode.Blocked */, 20 /* JobStatusCode.Suspended */,
                30 /* JobStatusCode.Paused */, 50 /* JobStatusCode.Executing */
            )
    );

-- A laned job restarts Blocked while another member runs, or when it was not running and an older member is
-- unfinished.
UPDATE _restart_job s
SET to_status = 15 /* JobStatusCode.Blocked */
WHERE
    s.action = 1 /* ControlAction.Applied */
    AND s.lane_id IS NOT NULL
    AND EXISTS (
        SELECT 1
        FROM {{schema}}.jobs_state o
        WHERE
            o.lane_id = s.lane_id
            AND o.lane_id IS NOT NULL
            AND o.job_status_code IN (
                10 /* JobStatusCode.Ready */, 15 /* JobStatusCode.Blocked */, 20 /* JobStatusCode.Suspended */,
                30 /* JobStatusCode.Paused */, 50 /* JobStatusCode.Executing */
            )
            AND o.job_id <> @p_job_id
            AND (
                o.job_status_code IN (
                    10 /* JobStatusCode.Ready */, 20 /* JobStatusCode.Suspended */,
                    50 /* JobStatusCode.Executing */
                )
                OR (
                    s.from_status NOT IN (10 /* JobStatusCode.Ready */, 20 /* JobStatusCode.Suspended */)
                    AND o.lane_position < s.lane_position
                )
            )
    );

-- A charged root is re-charged only while its schedule is live and below MaxOutstanding, checked under the state row's
-- lock; otherwise the restart is Rejected.
WITH capacity AS (
    SELECT st.schedule_id
    FROM {{schema}}.schedules_state st
    INNER JOIN _restart_job s ON s.schedule_id = st.schedule_id
    INNER JOIN {{schema}}.schedules js ON js.schedule_id = st.schedule_id
    INNER JOIN {{schema}}.definitions d ON d.definition_id = js.definition_id
    WHERE
        s.recharge
        AND s.action = 1 /* ControlAction.Applied */
        AND js.schedule_status_code <> 240 /* ScheduleStatusCode.Orphaned */
        AND d.definition_status_code <> 240 /* DefinitionStatusCode.Retired */
        AND st.outstanding_count < js.max_outstanding
    FOR UPDATE OF st
)
UPDATE _restart_job s
SET action = 3 /* ControlAction.Rejected */
WHERE
    s.recharge
    AND s.action = 1 /* ControlAction.Applied */
    AND NOT EXISTS (SELECT 1 FROM capacity);

-- A restart reopens the signal wait whose timeout ended the job: its last execution ended with reason wait-timed-out and
-- the signal between the first quotes of its message ("The wait for signal 'name' ...", rc.11: "Durable wait 'name' ...").
-- A timeout the handler went past ended nothing, so its expiry stays.
DELETE FROM {{schema}}.checkpoints e
USING _restart_job s
WHERE
    s.action = 1 /* ControlAction.Applied */
    AND s.from_status IN (200 /* JobStatusCode.Failed */, 220 /* JobStatusCode.Cancelled */)
    AND e.job_id = @p_job_id
    AND e.checkpoint_kind_code = 20 /* CheckpointKindCode.Signal */
    AND e.checkpoint_status_code = 150 /* CheckpointStatusCode.Expired */
    AND e.checkpoint_name = (
        SELECT split_part(f.event_message, '''', 2)
        FROM {{schema}}.events f
        JOIN {{schema}}.jobs_state r ON r.job_id = f.entity_id
        WHERE
            f.entity_code = 4 /* EntityCode.Job */
            AND f.entity_id = @p_job_id
            AND f.event_code IN (12 /* EventCode.JobExecutionYielded */, 13 /* EventCode.JobFailed */, 8 /* EventCode.JobCancelled */)
            AND f.execution_number = r.execution_number
            AND convert_from(f.details, 'UTF8')::jsonb ->> 'reason' = 'wait-timed-out'
            AND (f.event_message LIKE 'The wait for signal ''%' OR f.event_message LIKE 'Durable wait ''%')
        ORDER BY f.created_at_utc DESC, f.event_id DESC
        LIMIT 1
    );

-- A re-charged root's settled envelope is outstanding again, and takes its schedule's capacity once.
WITH recharged AS (
    UPDATE {{schema}}.checkpoints cp
    SET
        checkpoint_status_code = 10 /* CheckpointStatusCode.Pending */,
        execution_number = NULL,
        modified_at_utc = now(),
        version = cp.version + 1
    FROM _restart_job s
    WHERE
        cp.job_id = @p_job_id
        AND cp.checkpoint_kind_code = 60 /* CheckpointKindCode.Firing */
        AND cp.checkpoint_name = 'sys.firing'
        AND cp.checkpoint_status_code IN (
            100 /* CheckpointStatusCode.Succeeded */, 200 /* CheckpointStatusCode.Failed */, 220 /* CheckpointStatusCode.Cancelled */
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
    next_run_at_utc = CASE WHEN s.to_status = 40 /* JobStatusCode.Idle */ THEN NULL ELSE COALESCE(@p_next_run_at_utc, now()) END,
    leased_by_worker_id = NULL,
    lease_expires_at_utc = NULL,
    retention_until_utc = NULL,
    result_format_id = 0 /* JobPayloadFormat.None */,
    result = NULL,
    modified_at_utc = now(),
    version = r.version + 1
FROM _restart_job s
WHERE r.job_id = @p_job_id AND s.action = 1 /* ControlAction.Applied */;

-- The parent's latch on this job, locked by key whatever its status: an update skips a latch its snapshot reads as pending,
-- which would pass a raise that holds it and is writing an outcome the restart takes back. Locked, the update below sees it.
INSERT INTO _restart_job_latch (job_id)
SELECT c.job_id
FROM {{schema}}.checkpoints c
INNER JOIN _restart_job s ON c.job_id = s.parent_job_id
WHERE
    s.action = 1 /* ControlAction.Applied */
    AND c.checkpoint_kind_code = 50 /* CheckpointKindCode.Child */
    AND c.checkpoint_name = s.latch_name
FOR UPDATE OF c;

-- The restart takes back the outcome the parent's latch on this job holds, so the latch goes back to pending: the
-- parent's next replay waits for this job to land again instead of reading a result the restart cleared.
UPDATE {{schema}}.checkpoints c
SET
    checkpoint_status_code = 10 /* CheckpointStatusCode.Pending */,
    value_format_id = 0 /* JobPayloadFormat.None */,
    value = NULL,
    execution_number = NULL,
    modified_at_utc = now(),
    version = c.version + 1
FROM _restart_job s
WHERE
    s.action = 1 /* ControlAction.Applied */
    AND c.job_id = s.parent_job_id
    AND c.checkpoint_kind_code = 50 /* CheckpointKindCode.Child */
    AND c.checkpoint_name = s.latch_name
    AND c.checkpoint_status_code = 110 /* CheckpointStatusCode.Set */;

-- The members parked on the slot evaluate again now that it is Idle.
UPDATE {{schema}}.schedules_state st
SET
    next_evaluation_at_utc = now(),
    evaluation_status_code = 10 /* ScheduleEvaluationStatusCode.Scheduled */,
    modified_at_utc = now(),
    version = st.version + 1
FROM {{schema}}.schedules js
JOIN _restart_job s ON true
WHERE
    st.schedule_id = js.schedule_id
    AND js.job_id = @p_job_id
    AND s.action = 1 /* ControlAction.Applied */
    AND s.to_status = 40 /* JobStatusCode.Idle */
    AND st.evaluation_status_code IN (20 /* ScheduleEvaluationStatusCode.WaitingForCapacity */, 50 /* ScheduleEvaluationStatusCode.JobUnavailable */);

-- A failed at-most-once step, whose body threw, runs again on the operator's say-so; an interrupted one stays,
-- since only someone who reconciled its outcome can say it may run again.
DELETE FROM {{schema}}.steps st
WHERE
    st.job_id = @p_job_id
    AND st.step_status_code = 200 /* StepStatusCode.Failed */
    AND EXISTS (SELECT 1 FROM _restart_job s WHERE s.action = 1 /* ControlAction.Applied */);

INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id,
    entity_code, entity_id,
    definition_id, tenant_id, lineage_root_job_id,
    execution_number,
    event_message, actor, details_format_id, details
)
SELECT
    20 /* EventCode.JobRestarted */, now(), s.namespace_id,
    4 /* EntityCode.Job */, @p_job_id,
    s.definition_id, s.tenant_id, COALESCE(s.lineage_root_job_id, @p_job_id),
    s.execution_number,
    @p_event_message, @p_actor, @p_details_format_id, @p_details
FROM _restart_job s
WHERE s.action = 1 /* ControlAction.Applied */;

SELECT
    COALESCE(s.action, 2 /* ControlAction.NotFound */)::SMALLINT AS action,
    CASE WHEN s.action = 1 /* ControlAction.Applied */ THEN s.to_status ELSE s.from_status END AS status,
    CASE WHEN s.action = 1 /* ControlAction.Applied */ THEN s.from_version + 1 ELSE s.from_version END AS version
FROM (SELECT 1) one
LEFT JOIN _restart_job s ON true;
