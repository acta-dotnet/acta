-- One batch, one transaction; only the final SELECT selects a column. Lock order: the lane, then the
-- job's rows (docs/sql-internals.md, "Lane lock order"); lane_id never changes, so the
-- unlocked read that finds it is safe. The lane is written back as locked (same doc, "A read after a lock").
WITH resume_job_lock AS (
    SELECT l.lane_id
    FROM {{schema}}.lanes l
    WHERE l.lane_id = (SELECT r.lane_id FROM {{schema}}.jobs_state r WHERE r.job_id = @p_job_id)
    FOR UPDATE
)
UPDATE {{schema}}.lanes l
SET last_position = l.last_position
FROM resume_job_lock k
WHERE l.lane_id = k.lane_id;

-- The lock hands the job's id on rather than a later statement finding the job again, so a job the lock did not find
-- stays NotFound even when its enqueue commits in between.
SELECT
FROM set_config('acta.resume_job_target', ARRAY(
    SELECT resume_job_lock.job_id
    FROM (
        SELECT r.job_id
        FROM {{schema}}.jobs_state r
        JOIN {{schema}}.jobs j ON j.job_id = r.job_id
        WHERE r.job_id = @p_job_id
        FOR UPDATE OF r
    ) resume_job_lock
)::TEXT, true);

-- Decided after the locks, so a firing that the job row's holder settled while this resume waited reads settled.
SELECT
FROM set_config('acta.resume_job_decision', COALESCE((
    SELECT json_agg(d)::text
    FROM (
        SELECT
            r.job_status_code AS from_status, r.version AS from_version, j.namespace_id, COALESCE(j.lineage_root_job_id, j.job_id) AS lineage_root_job_id,
            j.definition_id, j.tenant_id, r.execution_number,
            CASE
                -- A laned job resumes Blocked while another member runs or an older member is unfinished.
                WHEN r.lane_id IS NOT NULL AND EXISTS (
                    SELECT 1
                    FROM {{schema}}.jobs_state o
                    WHERE
                        o.lane_id = r.lane_id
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
                            OR o.lane_position < r.lane_position
                        )
                ) THEN 15 /* JobStatusCode.Blocked */
                -- A slot with no firing outstanding resumes Idle, for admission to find; one paused mid-firing resumes
                -- Ready to run it.
                WHEN j.job_kind_code = 20 /* JobKindCode.Permanent */ AND NOT EXISTS (
                    SELECT 1
                    FROM {{schema}}.checkpoints cp
                    WHERE cp.job_id = j.job_id AND cp.checkpoint_kind_code = 60 /* CheckpointKindCode.Firing */
                        AND cp.checkpoint_name = 'sys.firing' AND cp.checkpoint_status_code = 10 /* CheckpointStatusCode.Pending */
                ) THEN 40 /* JobStatusCode.Idle */
                ELSE 10 /* JobStatusCode.Ready */
            END AS to_status
        FROM {{schema}}.jobs_state r
        JOIN {{schema}}.jobs j ON j.job_id = r.job_id
        WHERE r.job_id = ANY (current_setting('acta.resume_job_target')::BIGINT[])
    ) d
), '[]'), true);

UPDATE {{schema}}.jobs_state AS r
SET
    job_status_code = s.to_status,
    -- A resumed job keeps the time it was due at; one already past, or none, runs now. So does a next run that is a
    -- signal or child wait's timeout, which the suspend copied there: the handler sees a raise or a child's landing
    -- that came while the job was paused, or suspends again until that timeout.
    next_run_at_utc = CASE
        WHEN s.to_status = 40 /* JobStatusCode.Idle */ THEN NULL
        WHEN EXISTS (
            SELECT 1
            FROM {{schema}}.checkpoints cp
            WHERE
                cp.job_id = r.job_id
                AND cp.checkpoint_kind_code IN (20 /* CheckpointKindCode.Signal */, 50 /* CheckpointKindCode.Child */)
                AND cp.due_at_utc = r.next_run_at_utc
        ) THEN now()
        ELSE GREATEST(r.next_run_at_utc, now())
    END,
    modified_at_utc = now(),
    version = r.version + 1
FROM json_to_recordset(current_setting('acta.resume_job_decision')::json) AS s (
    from_status SMALLINT, from_version BIGINT, to_status SMALLINT)
WHERE
    r.job_id = @p_job_id
    AND (@p_expected_version IS NULL OR s.from_version = @p_expected_version)
    AND s.from_status = 30 /* JobStatusCode.Paused */;

-- The members parked on the slot evaluate again now that it is Idle.
UPDATE {{schema}}.schedules_state st
SET
    next_evaluation_at_utc = now(),
    evaluation_status_code = 10 /* ScheduleEvaluationStatusCode.Scheduled */,
    modified_at_utc = now(),
    version = st.version + 1
FROM {{schema}}.schedules js
JOIN json_to_recordset(current_setting('acta.resume_job_decision')::json) AS s (
    from_status SMALLINT, from_version BIGINT, to_status SMALLINT) ON true
WHERE
    st.schedule_id = js.schedule_id
    AND js.job_id = @p_job_id
    AND s.to_status = 40 /* JobStatusCode.Idle */
    AND s.from_status = 30 /* JobStatusCode.Paused */
    AND (@p_expected_version IS NULL OR s.from_version = @p_expected_version)
    AND st.evaluation_status_code IN (20 /* ScheduleEvaluationStatusCode.WaitingForCapacity */, 50 /* ScheduleEvaluationStatusCode.JobUnavailable */);

INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id,
    entity_code, entity_id,
    definition_id, tenant_id, lineage_root_job_id,
    execution_number,
    event_message, actor, details_format_id, details
)
SELECT
    20 /* EventCode.JobResumed */, now(), s.namespace_id,
    4 /* EntityCode.Job */, @p_job_id,
    s.definition_id, s.tenant_id, s.lineage_root_job_id,
    s.execution_number,
    @p_event_message, @p_actor, @p_details_format_id, @p_details
FROM json_to_recordset(current_setting('acta.resume_job_decision')::json) AS s (
    from_status SMALLINT, from_version BIGINT, namespace_id INT4, lineage_root_job_id BIGINT, definition_id INT4, tenant_id INT4,
    execution_number BIGINT)
WHERE
    (@p_expected_version IS NULL OR s.from_version = @p_expected_version)
    AND s.from_status = 30 /* JobStatusCode.Paused */;

SELECT
    CASE
        WHEN s.from_status IS NULL THEN 2 /* ControlAction.NotFound */
        WHEN @p_expected_version IS NOT NULL AND s.from_version <> @p_expected_version THEN 5 /* ControlAction.VersionConflict */
        WHEN s.from_status <> 30 /* JobStatusCode.Paused */ THEN 3 /* ControlAction.Rejected */
        ELSE 1 /* ControlAction.Applied */
    END::SMALLINT AS action,
    CASE
        WHEN s.from_status IS NULL THEN NULL
        WHEN @p_expected_version IS NOT NULL AND s.from_version <> @p_expected_version THEN s.from_status
        WHEN s.from_status <> 30 /* JobStatusCode.Paused */ THEN s.from_status
        ELSE s.to_status
    END AS status,
    CASE
        WHEN s.from_status IS NULL THEN NULL
        WHEN @p_expected_version IS NOT NULL AND s.from_version <> @p_expected_version THEN s.from_version
        WHEN s.from_status <> 30 /* JobStatusCode.Paused */ THEN s.from_version
        ELSE s.from_version + 1
    END AS version
FROM (SELECT 1) one
LEFT JOIN json_to_recordset(current_setting('acta.resume_job_decision')::json) AS s (
    from_status SMALLINT, from_version BIGINT, to_status SMALLINT) ON true;
