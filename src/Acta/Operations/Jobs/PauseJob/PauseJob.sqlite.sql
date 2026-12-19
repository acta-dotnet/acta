DROP TABLE IF EXISTS temp._pause_job;

CREATE TEMP TABLE _pause_job AS
SELECT j.job_id, r.job_status_code AS from_status, r.version AS from_version, r.execution_number, 0 AS lane_promoted
FROM {{schema}}.jobs j
JOIN {{schema}}.jobs_state r ON r.job_id = j.job_id
WHERE j.job_id = @p_job_id;

UPDATE {{schema}}.jobs_state
SET
    job_status_code = 30 /* JobStatus.Paused */,
    -- Always a next run: a resume re-arms a one-shot at it, and a slot's resume decides Idle or Ready for itself.
    next_run_at_utc = COALESCE(next_run_at_utc, {{now}}),
    modified_at_utc = {{now}},
    version = version + 1
WHERE
    job_id = @p_job_id
    AND (@p_expected_version IS NULL OR version = @p_expected_version)
    AND job_status_code IN (40 /* JobStatus.Idle */, 20 /* JobStatus.Suspended */, 10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */);

/* A paused running member leaves its lane with no runner, so the lane hands on as a settle would: to its first
   unfinished member by position if that member is Blocked and no member runs. Such a member is an older one a
   restart left waiting. */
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
        FROM temp._pause_job s
        JOIN {{schema}}.jobs_state paused ON paused.job_id = s.job_id
        WHERE
            s.from_status IN (10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */)
            AND (@p_expected_version IS NULL OR s.from_version = @p_expected_version)
            AND paused.job_status_code = 30 /* JobStatus.Paused */
            AND paused.lane_id = {{schema}}_jobs_state.lane_id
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
        WHERE
            m.lane_id = {{schema}}_jobs_state.lane_id
            AND m.lane_id IS NOT NULL
            AND m.job_status_code IN (
                10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
            )
        ORDER BY m.lane_position
        LIMIT 1
    );

-- Kept before the event below moves changes().
UPDATE temp._pause_job SET lane_promoted = changes() WHERE job_id = @p_job_id;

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
    16 /* EventCode.JobPaused */,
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
JOIN temp._pause_job s ON s.job_id = j.job_id
WHERE
    j.job_id = @p_job_id
    AND (@p_expected_version IS NULL OR s.from_version = @p_expected_version)
    AND s.from_status IN (40 /* JobStatus.Idle */, 20 /* JobStatus.Suspended */, 10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */);

SELECT
    CASE
        WHEN s.job_id IS NULL THEN 2 /* ControlAction.NotFound */
        WHEN @p_expected_version IS NOT NULL AND s.from_version <> @p_expected_version THEN 5 /* ControlAction.VersionConflict */
        -- A pause of a job already paused writes nothing, as a repeat raise does not.
        WHEN s.from_status = 30 /* JobStatus.Paused */ THEN 6 /* ControlAction.AlreadyInState */
        WHEN s.from_status IN (40 /* JobStatus.Idle */, 20 /* JobStatus.Suspended */, 10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */) THEN 1 /* ControlAction.Applied */
        ELSE 3 /* ControlAction.Rejected */
    END AS action,
    CASE
        WHEN s.job_id IS NULL THEN NULL
        WHEN @p_expected_version IS NOT NULL AND s.from_version <> @p_expected_version THEN s.from_status
        WHEN s.from_status IN (40 /* JobStatus.Idle */, 20 /* JobStatus.Suspended */, 10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */) THEN 30 /* JobStatus.Paused */
        ELSE s.from_status
    END AS status,
    CASE
        WHEN s.job_id IS NULL THEN NULL
        WHEN @p_expected_version IS NOT NULL AND s.from_version <> @p_expected_version THEN s.from_version
        WHEN s.from_status IN (40 /* JobStatus.Idle */, 20 /* JobStatus.Suspended */, 10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */) THEN s.from_version + 1
        ELSE s.from_version
    END AS version,
    COALESCE(s.lane_promoted, 0) AS lane_promoted
FROM (SELECT @p_job_id AS qid) q
LEFT JOIN temp._pause_job s ON s.job_id = q.qid;
