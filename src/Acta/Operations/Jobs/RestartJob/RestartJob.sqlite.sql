DROP TABLE IF EXISTS temp._restart_job;

-- A laned job restarts Ready unless another member runs, or it was not running and an older member is
-- unfinished (docs/sql-internals.md, "Lane lock order").
CREATE TEMP TABLE _restart_job AS
SELECT
    j.job_id,
    r.job_status_code AS from_status,
    r.version AS from_version,
    CASE
        WHEN r.job_status_code = 50 /* JobStatusCode.Executing */ THEN 1
        -- A job past its Strict deadline would be cancelled again at admission, so it is not restarted: a new job is.
        WHEN j.job_kind_code <> 20 /* JobKindCode.Permanent */ AND EXISTS (
            SELECT 1
            FROM {{schema}}.definitions d
            WHERE
                d.definition_id = j.definition_id
                AND d.deadline_behavior_code_effective = 10 /* DeadlineBehaviorCode.Strict */
                AND d.deadline_seconds_effective > 0
                AND j.created_at_utc + d.deadline_seconds_effective * 1000 <= {{now}}
        ) THEN 1
        -- A slot whose firing is still outstanding is not restarted around it; one with none restarts Idle, for admission.
        WHEN j.job_kind_code = 20 /* JobKindCode.Permanent */ AND EXISTS (
            SELECT 1
            FROM {{schema}}.checkpoints cp
            WHERE cp.job_id = j.job_id AND cp.checkpoint_kind_code = 60 /* CheckpointKindCode.Firing */
                AND cp.checkpoint_name = 'sys.firing' AND cp.checkpoint_status_code = 10 /* CheckpointStatusCode.Pending */
        ) THEN 1
        ELSE 0
    END AS rejected,
    CASE
        WHEN j.job_kind_code = 20 /* JobKindCode.Permanent */ THEN 40 /* JobStatusCode.Idle */
        WHEN
            r.lane_id IS NOT NULL
            AND EXISTS (
                SELECT 1
                FROM {{schema}}.jobs_state o
                WHERE
                    o.lane_id = r.lane_id
                    AND o.lane_id IS NOT NULL
                    AND o.job_status_code IN (
                        10 /* JobStatusCode.Ready */, 15 /* JobStatusCode.Blocked */, 20 /* JobStatusCode.Suspended */,
                        30 /* JobStatusCode.Paused */, 50 /* JobStatusCode.Executing */
                    )
                    AND o.job_id <> r.job_id
                    AND (
                        o.job_status_code IN (
                            10 /* JobStatusCode.Ready */, 20 /* JobStatusCode.Suspended */,
                            50 /* JobStatusCode.Executing */
                        )
                        OR (
                            r.job_status_code NOT IN (
                                10 /* JobStatusCode.Ready */, 20 /* JobStatusCode.Suspended */
                            )
                            AND o.lane_position < r.lane_position
                        )
                    )
            )
            THEN 15 /* JobStatusCode.Blocked */
        ELSE 10 /* JobStatusCode.Ready */
    END AS to_status,
    -- A finished charged root runs again as a new firing of its schedule, charged to it again.
    CASE
        WHEN j.schedule_id IS NOT NULL AND r.job_status_code IN (100 /* JobStatusCode.Succeeded */, 200 /* JobStatusCode.Failed */, 220 /* JobStatusCode.Cancelled */)
            THEN 1
        ELSE 0
    END AS recharge
FROM {{schema}}.jobs j
JOIN {{schema}}.jobs_state r ON r.job_id = j.job_id
WHERE j.job_id = @p_job_id;

-- A charged root is re-charged only while its schedule is live and below MaxOutstanding; otherwise the restart is Rejected.
UPDATE temp._restart_job
SET rejected = 1
WHERE
    recharge = 1
    AND NOT EXISTS (
        SELECT 1
        FROM {{schema}}.jobs j
        JOIN {{schema}}.schedules js ON js.schedule_id = j.schedule_id
        JOIN {{schema}}.schedules_state st ON st.schedule_id = js.schedule_id
        JOIN {{schema}}.definitions d ON d.definition_id = js.definition_id
        WHERE
            j.job_id = @p_job_id
            AND js.schedule_status_code <> 240 /* ScheduleStatusCode.Orphaned */
            AND d.definition_status_code <> 240 /* DefinitionStatusCode.Retired */
            AND st.outstanding_count < js.max_outstanding
    );

-- A finished laned job is not reactivated while an unfinished ancestor or descendant sits in its lane, the
-- state the enqueue ancestor guard refuses (docs/sql-internals.md, "Lane lock order").
UPDATE temp._restart_job
SET rejected = 1
WHERE
    from_status IN (100 /* JobStatusCode.Succeeded */, 200 /* JobStatusCode.Failed */, 220 /* JobStatusCode.Cancelled */)
    AND EXISTS (
        WITH RECURSIVE
            ancestors (job_id, parent_job_id) AS (
                SELECT a.job_id, a.parent_job_id
                FROM {{schema}}.jobs a
                WHERE a.job_id = (SELECT j.parent_job_id FROM {{schema}}.jobs j WHERE j.job_id = @p_job_id)
                UNION ALL
                SELECT a.job_id, a.parent_job_id
                FROM {{schema}}.jobs a
                JOIN ancestors c ON a.job_id = c.parent_job_id
            ),
            descendants (job_id) AS (
                SELECT d.job_id
                FROM {{schema}}.jobs d
                WHERE d.parent_job_id = @p_job_id
                UNION ALL
                SELECT d.job_id
                FROM {{schema}}.jobs d
                JOIN descendants c ON d.parent_job_id = c.job_id
            ),
            lineage (job_id) AS (
                SELECT a.job_id FROM ancestors a
                UNION ALL
                SELECT d.job_id FROM descendants d
            )
        SELECT 1
        FROM lineage c
        JOIN {{schema}}.jobs_state lr ON lr.job_id = c.job_id
        JOIN {{schema}}.jobs_state r ON r.job_id = @p_job_id
        WHERE
            lr.lane_id = r.lane_id
            AND lr.job_status_code IN (
                10 /* JobStatusCode.Ready */, 15 /* JobStatusCode.Blocked */, 20 /* JobStatusCode.Suspended */,
                30 /* JobStatusCode.Paused */, 50 /* JobStatusCode.Executing */
            )
    );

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
    actor,
    details_format_id,
    details)
SELECT
    20 /* EventCode.JobRestarted */,
    {{now}},
    j.namespace_id,
    4 /* EntityCode.Job */,
    j.job_id,
    j.definition_id,
    j.tenant_id,
    COALESCE(j.lineage_root_job_id, j.job_id),
    r.execution_number,
    @p_event_message,
    @p_actor,
    @p_details_format_id,
    @p_details
FROM {{schema}}.jobs j
JOIN {{schema}}.jobs_state r ON r.job_id = j.job_id
JOIN temp._restart_job s ON s.job_id = j.job_id
WHERE
    j.job_id = @p_job_id
    AND (@p_expected_version IS NULL OR r.version = @p_expected_version)
    AND s.rejected = 0;

-- A restart reopens the signal wait whose timeout ended the job: its last execution ended with reason wait-timed-out and
-- the signal between the first quotes of its message ("The wait for signal 'name' ...", rc.11: "Durable wait 'name' ...").
-- A timeout the handler went past ended nothing, so its expiry stays.
DELETE FROM {{schema}}.checkpoints
WHERE
    job_id = @p_job_id
    AND checkpoint_kind_code = 20 /* CheckpointKindCode.Signal */
    AND checkpoint_status_code = 150 /* CheckpointStatusCode.Expired */
    AND (SELECT s.from_status FROM temp._restart_job s) IN (200 /* JobStatusCode.Failed */, 220 /* JobStatusCode.Cancelled */)
    AND (SELECT s.rejected FROM temp._restart_job s) = 0
    AND (@p_expected_version IS NULL OR (SELECT s.from_version FROM temp._restart_job s) = @p_expected_version)
    AND checkpoint_name = (
        SELECT substr(q.tail, 1, instr(q.tail, '''') - 1)
        FROM (
            SELECT substr(f.event_message, instr(f.event_message, '''') + 1) AS tail
            FROM {{schema}}.events f
            JOIN {{schema}}.jobs_state r ON r.job_id = f.entity_id
            WHERE
                f.entity_code = 4 /* EntityCode.Job */
                AND f.entity_id = @p_job_id
                AND f.event_code IN (12 /* EventCode.JobExecutionYielded */, 13 /* EventCode.JobFailed */, 8 /* EventCode.JobCancelled */)
                AND f.execution_number = r.execution_number
                AND json_extract(CAST(f.details AS TEXT), '$.reason') = 'wait-timed-out'
                AND (f.event_message LIKE 'The wait for signal ''%' OR f.event_message LIKE 'Durable wait ''%')
            ORDER BY f.created_at_utc DESC, f.event_id DESC
            LIMIT 1
        ) q
    );

-- A failed at-most-once step, whose body threw, runs again on the operator's say-so; an interrupted one
-- stays, since only someone who reconciled its outcome can say it may run again.
DELETE FROM {{schema}}.steps
WHERE
    job_id = @p_job_id
    AND step_status_code = 200 /* StepStatusCode.Failed */
    AND (SELECT s.rejected FROM temp._restart_job s) = 0
    AND (@p_expected_version IS NULL OR (SELECT s.from_version FROM temp._restart_job s) = @p_expected_version);

UPDATE {{schema}}.jobs_state
SET
    job_status_code = (SELECT s.to_status FROM temp._restart_job s),
    failure_count = 0,
    next_run_at_utc = CASE
        WHEN (SELECT s.to_status FROM temp._restart_job s) = 40 /* JobStatusCode.Idle */ THEN NULL
        ELSE COALESCE(@p_next_run_at_utc, {{now}})
    END,
    leased_by_worker_id = NULL,
    lease_expires_at_utc = NULL,
    retention_until_utc = NULL,
    result_format_id = 0 /* JobPayloadFormat.None */,
    result = NULL,
    modified_at_utc = {{now}},
    version = version + 1
WHERE
    job_id = @p_job_id
    AND (@p_expected_version IS NULL OR version = @p_expected_version)
    AND (SELECT s.rejected FROM temp._restart_job s) = 0;

-- The restart takes back the outcome the parent's latch on this job holds, so the latch goes back to pending: the
-- parent's next replay waits for this job to land again instead of reading a result the restart cleared.
UPDATE {{schema}}.checkpoints
SET
    checkpoint_status_code = 10 /* CheckpointStatusCode.Pending */,
    value_format_id = 0 /* JobPayloadFormat.None */,
    value = NULL,
    execution_number = NULL,
    modified_at_utc = {{now}},
    version = version + 1
WHERE
    (job_id, checkpoint_name) = (
        SELECT j.parent_job_id, 'sys.child.' || replace(j.job_ref, '-', '') FROM {{schema}}.jobs j WHERE j.job_id = @p_job_id
    )
    AND checkpoint_kind_code = 50 /* CheckpointKindCode.Child */
    AND checkpoint_status_code = 110 /* CheckpointStatusCode.Set */
    AND EXISTS (
        SELECT 1
        FROM temp._restart_job s
        WHERE s.rejected = 0 AND (@p_expected_version IS NULL OR s.from_version = @p_expected_version)
    );

-- A re-charged root's settled envelope is outstanding again, and takes its schedule's capacity once: the charge is
-- the envelope rows the update moved, which changes() counts.
UPDATE {{schema}}.checkpoints
SET
    checkpoint_status_code = 10 /* CheckpointStatusCode.Pending */,
    execution_number = NULL,
    modified_at_utc = {{now}},
    version = version + 1
WHERE
    job_id = @p_job_id
    AND checkpoint_kind_code = 60 /* CheckpointKindCode.Firing */
    AND checkpoint_name = 'sys.firing'
    AND checkpoint_status_code IN (
        100 /* CheckpointStatusCode.Succeeded */, 200 /* CheckpointStatusCode.Failed */, 220 /* CheckpointStatusCode.Cancelled */
    )
    AND EXISTS (
        SELECT 1
        FROM temp._restart_job s
        WHERE s.recharge = 1 AND s.rejected = 0 AND (@p_expected_version IS NULL OR s.from_version = @p_expected_version)
    );

UPDATE {{schema}}.schedules_state
SET
    outstanding_count = outstanding_count + changes(),
    modified_at_utc = {{now}},
    version = version + 1
WHERE
    schedule_id = (SELECT j.schedule_id FROM {{schema}}.jobs j WHERE j.job_id = @p_job_id)
    AND changes() > 0;

-- The members parked on the slot evaluate again now that it is Idle.
UPDATE {{schema}}.schedules_state
SET
    next_evaluation_at_utc = {{now}},
    evaluation_status_code = 10 /* ScheduleEvaluationStatusCode.Scheduled */,
    modified_at_utc = {{now}},
    version = version + 1
WHERE
    schedule_id IN (SELECT js.schedule_id FROM {{schema}}.schedules js WHERE js.job_id = @p_job_id)
    AND evaluation_status_code IN (20 /* ScheduleEvaluationStatusCode.WaitingForCapacity */, 50 /* ScheduleEvaluationStatusCode.JobUnavailable */)
    AND EXISTS (
        SELECT 1
        FROM temp._restart_job s
        WHERE
            s.rejected = 0
            AND s.to_status = 40 /* JobStatusCode.Idle */
            AND (@p_expected_version IS NULL OR s.from_version = @p_expected_version)
    );

SELECT
    CASE
        WHEN s.job_id IS NULL THEN 2 /* ControlAction.NotFound */
        WHEN @p_expected_version IS NOT NULL AND s.from_version <> @p_expected_version THEN 5 /* ControlAction.VersionConflict */
        WHEN s.rejected = 1 THEN 3 /* ControlAction.Rejected */
        ELSE 1 /* ControlAction.Applied */
    END AS action,
    CASE
        WHEN s.job_id IS NULL THEN NULL
        WHEN @p_expected_version IS NOT NULL AND s.from_version <> @p_expected_version THEN s.from_status
        WHEN s.rejected = 1 THEN s.from_status
        ELSE s.to_status
    END AS status,
    CASE
        WHEN s.job_id IS NULL THEN NULL
        WHEN @p_expected_version IS NOT NULL AND s.from_version <> @p_expected_version THEN s.from_version
        WHEN s.rejected = 1 THEN s.from_version
        ELSE s.from_version + 1
    END AS version
FROM (SELECT @p_job_id AS qid) q
LEFT JOIN temp._restart_job s ON s.job_id = q.qid;
