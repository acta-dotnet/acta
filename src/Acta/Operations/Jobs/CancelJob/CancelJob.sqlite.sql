-- A cancel an ancestor's expired child wait makes lands only while that attempt holds the ancestor's row
-- (docs/sql-internals.md, "Execution fence"). An operator's or the engine's cancel carries no fence.
SELECT ACTA_ERROR('ACTA:EXECUTION_FENCED:cancel_job: the awaiting job is no longer executing this attempt.')
WHERE
    @p_fence_job_id IS NOT NULL
    AND NOT EXISTS (
        SELECT 1
        FROM {{schema}}.jobs_state fr
        WHERE
            fr.job_id = @p_fence_job_id
            AND fr.job_status_code = 50 /* JobStatus.Executing */
            AND fr.execution_number = @p_fence_execution_number
            AND fr.leased_by_worker_id = @p_fence_worker_id
    );

-- A descendant walk cancels only while its root is still Cancelled: a child the root enqueued after a restart
-- commits after that restart, so a walk that finds the child finds the root moved too.
SELECT ACTA_ERROR('ACTA:CANCEL_WALK_ENDED:cancel_job: the walk''s root is no longer cancelled.')
WHERE
    @p_walk_root_job_id IS NOT NULL
    AND NOT EXISTS (
        SELECT 1
        FROM {{schema}}.jobs_state wr
        WHERE wr.job_id = @p_walk_root_job_id AND wr.job_status_code = 220 /* JobStatus.Cancelled */
    );

DROP TABLE IF EXISTS temp._cancel_job;

CREATE TEMP TABLE _cancel_job AS
SELECT
    j.job_id, r.job_status_code AS from_status, j.parent_job_id, j.job_ref, r.version AS from_version,
    r.execution_number, r.leased_by_worker_id AS worker_id, 0 AS lane_promoted
FROM {{schema}}.jobs j
JOIN {{schema}}.jobs_state r ON r.job_id = j.job_id
WHERE j.job_id = @p_job_id;

UPDATE {{schema}}.jobs_state
SET
    job_status_code = 220 /* JobStatus.Cancelled */,
    next_run_at_utc = NULL,
    leased_by_worker_id = NULL,
    lease_expires_at_utc = NULL,
    retention_until_utc = {{now}} + (
        SELECT jd.retention_seconds_effective
        FROM {{schema}}.definitions jd
        JOIN {{schema}}.jobs j2 ON j2.job_id = {{schema}}_jobs_state.job_id
        WHERE jd.definition_id = j2.definition_id
    ) * 1000,
    modified_at_utc = {{now}},
    version = version + 1
WHERE
    job_id = @p_job_id
    AND (@p_expected_version IS NULL OR version = @p_expected_version)
    AND job_status_code IN (40 /* JobStatus.Idle */, 30 /* JobStatus.Paused */, 20 /* JobStatus.Suspended */, 10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 50 /* JobStatus.Executing */);

-- A cancelled job's outstanding firing settles with it; a running attempt's completion then finds the row moved
-- and settles nothing twice.
UPDATE {{schema}}.checkpoints
SET
    checkpoint_status_code = 220 /* CheckpointStatus.Cancelled */,
    execution_number = NULL,
    modified_at_utc = {{now}},
    version = version + 1
WHERE
    job_id = @p_job_id
    AND checkpoint_kind_code = 60 /* CheckpointKind.Firing */
    AND checkpoint_name = 'sys.firing'
    AND checkpoint_status_code = 10 /* CheckpointStatus.Pending */
    AND EXISTS (
        SELECT 1
        FROM temp._cancel_job s
        WHERE
            (@p_expected_version IS NULL OR s.from_version = @p_expected_version)
            AND s.from_status IN (40 /* JobStatus.Idle */, 30 /* JobStatus.Paused */, 20 /* JobStatus.Suspended */, 10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 50 /* JobStatus.Executing */)
    );

/* A charged root releases its schedule's capacity for the envelope settled above, and wakes the schedule when it
   waited for it. */
/* changes() counts the envelope the update above settled. */
UPDATE {{schema}}.schedules_state
SET
    outstanding_count = outstanding_count - changes(),
    next_evaluation_at_utc = CASE
        WHEN evaluation_status_code = 20 /* ScheduleEvaluationStatus.WaitingForCapacity */ THEN {{now}}
        ELSE next_evaluation_at_utc
    END,
    evaluation_status_code = CASE
        WHEN evaluation_status_code = 20 /* ScheduleEvaluationStatus.WaitingForCapacity */ THEN 10 /* ScheduleEvaluationStatus.Scheduled */
        ELSE evaluation_status_code
    END,
    modified_at_utc = {{now}},
    version = version + 1
WHERE
    schedule_id = (SELECT j.schedule_id FROM {{schema}}.jobs j WHERE j.job_id = @p_job_id)
    AND changes() > 0;

/* A cancelled head hands its lane to the next member; a cancelled Blocked follower leaves the head where it is,
   which the promotion reads for itself. */
/* A restarted member can wait Blocked below a running one, so the first unfinished member is promoted only while
   no member runs (docs/sql-internals.md, "Lane lock order"). */
/* A cancel that did not apply hands nothing on. The immediate transaction is the lane's mutex on SQLite. */
UPDATE {{schema}}.jobs_state
SET
    job_status_code = 10 /* JobStatus.Ready */,
    next_run_at_utc = MAX(next_run_at_utc, {{now}}),
    modified_at_utc = {{now}},
    version = version + 1
WHERE
    job_status_code = 15 /* JobStatus.Blocked */
    AND EXISTS (
        SELECT 1
        FROM temp._cancel_job s
        WHERE
            (@p_expected_version IS NULL OR s.from_version = @p_expected_version)
            AND s.from_status IN (40 /* JobStatus.Idle */, 30 /* JobStatus.Paused */, 20 /* JobStatus.Suspended */, 10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 50 /* JobStatus.Executing */)
    )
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
    AND job_id = (
        SELECT m.job_id
        FROM {{schema}}.jobs_state m
        JOIN {{schema}}.jobs_state cancelled ON cancelled.lane_id = m.lane_id
        WHERE
            cancelled.job_id = @p_job_id
            AND m.lane_id IS NOT NULL
            AND m.job_status_code IN (
                10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
            )
        ORDER BY m.lane_position
        LIMIT 1
    );

-- Kept before the events below move changes().
UPDATE temp._cancel_job SET lane_promoted = changes() WHERE job_id = @p_job_id;

-- An executing job's attempt yields first, then the job is cancelled; the cancel's sentence is on the job's
-- event alone. The attempt's details lead with its outcome, then the cancel's own: the writer's payload is a
-- compact JSON object, so its members follow the outcome once its opening brace is dropped.
INSERT INTO {{schema}}.events (
    event_code,
    created_at_utc,
    namespace_id,
    worker_id,
    entity_code,
    entity_id,
    definition_id,
    tenant_id,
    lineage_root_job_id,
    execution_number,
    actor,
    details_format_id,
    details)
SELECT
    12 /* EventCode.JobExecutionYielded */,
    {{now}},
    j.namespace_id,
    s.worker_id,
    4 /* EntityKind.Job */,
    j.job_id,
    j.definition_id,
    j.tenant_id,
    COALESCE(j.lineage_root_job_id, j.job_id),
    s.execution_number,
    @p_actor,
    1 /* JobPayloadFormat.Json */,
    CAST(CASE
        WHEN @p_details IS NULL THEN '{"outcome":"cancelled"}'
        ELSE '{"outcome":"cancelled",' || substr(@p_details, 2)
    END AS BLOB)
FROM {{schema}}.jobs j
JOIN temp._cancel_job s ON s.job_id = j.job_id
WHERE
    j.job_id = @p_job_id
    AND j.event_recording_code = 20 /* EventRecording.Audit */
    AND (@p_expected_version IS NULL OR s.from_version = @p_expected_version)
    AND s.from_status = 50 /* JobStatus.Executing */;

-- A caller's own cancel is recorded at every level; one an ancestor's cancel or attempt cascades, only at Audit.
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
    8 /* EventCode.JobCancelled */,
    {{now}},
    j.namespace_id,
    4 /* EntityKind.Job */,
    j.job_id,
    j.definition_id,
    j.tenant_id,
    COALESCE(j.lineage_root_job_id, j.job_id),
    s.execution_number,
    @p_event_message,
    @p_actor,
    @p_details_format_id,
    @p_details
FROM {{schema}}.jobs j
JOIN temp._cancel_job s ON s.job_id = j.job_id
WHERE
    j.job_id = @p_job_id
    AND (j.event_recording_code = 20 /* EventRecording.Audit */ OR (@p_fence_job_id IS NULL AND @p_walk_root_job_id IS NULL))
    AND (@p_expected_version IS NULL OR s.from_version = @p_expected_version)
    AND s.from_status IN (40 /* JobStatus.Idle */, 30 /* JobStatus.Paused */, 20 /* JobStatus.Suspended */, 10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 50 /* JobStatus.Executing */);

SELECT
    CASE
        WHEN s.job_id IS NULL THEN 2 /* ControlAction.NotFound */
        WHEN @p_expected_version IS NOT NULL AND s.from_version <> @p_expected_version THEN 5 /* ControlAction.VersionConflict */
        -- A cancel of a job already cancelled writes nothing, as a repeat raise does not.
        WHEN s.from_status = 220 /* JobStatus.Cancelled */ THEN 6 /* ControlAction.AlreadyInState */
        WHEN s.from_status IN (40 /* JobStatus.Idle */, 30 /* JobStatus.Paused */, 20 /* JobStatus.Suspended */, 10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 50 /* JobStatus.Executing */) THEN 1 /* ControlAction.Applied */
        ELSE 3 /* ControlAction.Rejected */
    END AS action,
    CASE
        WHEN s.job_id IS NULL THEN NULL
        WHEN @p_expected_version IS NOT NULL AND s.from_version <> @p_expected_version THEN s.from_status
        WHEN s.from_status IN (40 /* JobStatus.Idle */, 30 /* JobStatus.Paused */, 20 /* JobStatus.Suspended */, 10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 50 /* JobStatus.Executing */) THEN 220 /* JobStatus.Cancelled */
        ELSE s.from_status
    END AS status,
    s.parent_job_id,
    s.job_ref,
    CASE
        WHEN s.job_id IS NULL THEN NULL
        WHEN @p_expected_version IS NOT NULL AND s.from_version <> @p_expected_version THEN s.from_version
        WHEN s.from_status IN (40 /* JobStatus.Idle */, 30 /* JobStatus.Paused */, 20 /* JobStatus.Suspended */, 10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 50 /* JobStatus.Executing */) THEN s.from_version + 1
        ELSE s.from_version
    END AS version,
    COALESCE(s.lane_promoted, 0) AS lane_promoted
FROM (SELECT @p_job_id AS qid) q
LEFT JOIN temp._cancel_job s ON s.job_id = q.qid;
