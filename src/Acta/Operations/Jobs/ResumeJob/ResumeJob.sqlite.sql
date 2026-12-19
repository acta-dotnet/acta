DROP TABLE IF EXISTS temp._resume_job;

CREATE TEMP TABLE _resume_job AS
SELECT
    j.job_id,
    r.job_status_code AS from_status,
    r.version AS from_version,
    r.execution_number,
    /* A laned job resumes Blocked while another member runs or an older member is unfinished (docs/sql-internals.md,
       "Lane lock order"). */
    /* The immediate transaction is the lane's mutex on SQLite. */
    /* A slot with no firing outstanding resumes Idle, for admission to find; one paused mid-firing resumes Ready to
       run it. */
    CASE
        WHEN
            r.lane_id IS NOT NULL
            AND EXISTS (
                SELECT 1
                FROM {{schema}}.jobs_state o
                WHERE
                    o.lane_id = r.lane_id
                    AND o.lane_id IS NOT NULL
                    AND o.job_status_code IN (
                        10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                        30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                    )
                    AND o.job_id <> r.job_id
                    AND (
                        o.job_status_code IN (
                            10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */,
                            50 /* JobStatus.Executing */
                        )
                        OR o.lane_position < r.lane_position
                    )
            )
            THEN 15 /* JobStatus.Blocked */
        WHEN j.job_kind_code = 20 /* JobKind.Permanent */ AND NOT EXISTS (
            SELECT 1
            FROM {{schema}}.checkpoints cp
            WHERE cp.job_id = j.job_id AND cp.checkpoint_kind_code = 60 /* CheckpointKind.Firing */
                AND cp.checkpoint_name = 'sys.firing' AND cp.checkpoint_status_code = 10 /* CheckpointStatus.Pending */
        ) THEN 40 /* JobStatus.Idle */
        ELSE 10 /* JobStatus.Ready */
    END AS to_status
FROM {{schema}}.jobs j
JOIN {{schema}}.jobs_state r ON r.job_id = j.job_id
WHERE j.job_id = @p_job_id;

UPDATE {{schema}}.jobs_state
SET
    job_status_code = (SELECT s.to_status FROM temp._resume_job s),
    -- A resumed job keeps the time it was due at; one already past, or none, runs now. So does a next run that is a
    -- signal or child wait's timeout, which the suspend copied there: the handler sees a raise or a child's landing
    -- that came while the job was paused, or suspends again until that timeout.
    next_run_at_utc = CASE
        WHEN (SELECT s.to_status FROM temp._resume_job s) = 40 /* JobStatus.Idle */ THEN NULL
        WHEN EXISTS (
            SELECT 1
            FROM {{schema}}.checkpoints cp
            WHERE
                cp.job_id = @p_job_id
                AND cp.checkpoint_kind_code IN (20 /* CheckpointKind.Signal */, 50 /* CheckpointKind.Child */)
                AND cp.due_at_utc = {{schema}}_jobs_state.next_run_at_utc
        ) THEN {{now}}
        WHEN next_run_at_utc > {{now}} THEN next_run_at_utc
        ELSE {{now}}
    END,
    modified_at_utc = {{now}},
    version = version + 1
WHERE
    job_id = @p_job_id
    AND (@p_expected_version IS NULL OR version = @p_expected_version)
    AND job_status_code = 30 /* JobStatus.Paused */;

-- The members parked on the slot evaluate again now that it is Idle.
UPDATE {{schema}}.schedules_state
SET
    next_evaluation_at_utc = {{now}},
    evaluation_status_code = 10 /* ScheduleEvaluationStatus.Scheduled */,
    modified_at_utc = {{now}},
    version = version + 1
WHERE
    schedule_id IN (SELECT js.schedule_id FROM {{schema}}.schedules js WHERE js.job_id = @p_job_id)
    AND evaluation_status_code IN (20 /* ScheduleEvaluationStatus.WaitingForCapacity */, 50 /* ScheduleEvaluationStatus.JobUnavailable */)
    AND EXISTS (
        SELECT 1
        FROM temp._resume_job s
        WHERE
            s.to_status = 40 /* JobStatus.Idle */
            AND s.from_status = 30 /* JobStatus.Paused */
            AND (@p_expected_version IS NULL OR s.from_version = @p_expected_version)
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
    20 /* EventCode.JobResumed */,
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
JOIN temp._resume_job s ON s.job_id = j.job_id
WHERE
    j.job_id = @p_job_id
    AND (@p_expected_version IS NULL OR s.from_version = @p_expected_version)
    AND s.from_status = 30 /* JobStatus.Paused */;

SELECT
    CASE
        WHEN s.job_id IS NULL THEN 2 /* ControlAction.NotFound */
        WHEN @p_expected_version IS NOT NULL AND s.from_version <> @p_expected_version THEN 5 /* ControlAction.VersionConflict */
        WHEN s.from_status = 30 /* JobStatus.Paused */ THEN 1 /* ControlAction.Applied */
        ELSE 3 /* ControlAction.Rejected */
    END AS action,
    CASE
        WHEN s.job_id IS NULL THEN NULL
        WHEN @p_expected_version IS NOT NULL AND s.from_version <> @p_expected_version THEN s.from_status
        WHEN s.from_status = 30 /* JobStatus.Paused */ THEN s.to_status
        ELSE s.from_status
    END AS status,
    CASE
        WHEN s.job_id IS NULL THEN NULL
        WHEN @p_expected_version IS NOT NULL AND s.from_version <> @p_expected_version THEN s.from_version
        WHEN s.from_status = 30 /* JobStatus.Paused */ THEN s.from_version + 1
        ELSE s.from_version
    END AS version
FROM (SELECT @p_job_id AS qid) q
LEFT JOIN temp._resume_job s ON s.job_id = q.qid;
