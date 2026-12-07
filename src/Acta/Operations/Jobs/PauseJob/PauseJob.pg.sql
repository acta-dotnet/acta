-- One batch, one transaction; only the final SELECT selects a column. Lock order: the lane, then the
-- job's rows (docs/sql-internals.md, "Lane lock order"); lane_id never changes, so the
-- unlocked read that finds it is safe. The lane is written back as locked (same doc, "A read after a lock").
WITH pause_job_lock AS (
    SELECT l.lane_id
    FROM {{schema}}.lanes l
    WHERE l.lane_id = (SELECT r.lane_id FROM {{schema}}.jobs_state r WHERE r.job_id = @p_job_id)
    FOR UPDATE
)
UPDATE {{schema}}.lanes l
SET last_position = l.last_position
FROM pause_job_lock k
WHERE l.lane_id = k.lane_id;

-- The job as its lock found it, read in the locking statement so a job the lock did not find stays NotFound. A Blocked
-- follower may be paused too; a paused member still holds its place in the lane.
SELECT
FROM set_config('acta.pause_job_decision', COALESCE((
    SELECT json_agg(pause_job_lock)::text
    FROM (
        SELECT
            r.job_status_code AS from_status, r.version AS from_version, r.lane_id, j.namespace_id, COALESCE(j.lineage_root_job_id, j.job_id) AS lineage_root_job_id,
            j.definition_id, j.tenant_id, r.execution_number,
            (@p_expected_version IS NULL OR r.version = @p_expected_version)
            AND r.job_status_code IN (
                40 /* JobStatusCode.Idle */, 20 /* JobStatusCode.Suspended */, 10 /* JobStatusCode.Ready */, 15 /* JobStatusCode.Blocked */
            ) AS applied
        FROM {{schema}}.jobs_state r
        JOIN {{schema}}.jobs j ON j.job_id = r.job_id
        WHERE r.job_id = @p_job_id
        FOR UPDATE OF r
    ) pause_job_lock
), '[]'), true);

UPDATE {{schema}}.jobs_state AS r
SET
    job_status_code = 30 /* JobStatusCode.Paused */,
    -- Always a next run: a resume re-arms a one-shot at it, and a slot's resume decides Idle or Ready for itself.
    next_run_at_utc = COALESCE(r.next_run_at_utc, now()),
    modified_at_utc = now(),
    version = r.version + 1
FROM json_to_recordset(current_setting('acta.pause_job_decision')::json) AS s (applied BOOLEAN)
WHERE r.job_id = @p_job_id AND s.applied;

-- A paused running member leaves its lane with no runner, so the lane hands on as a settle would: to the
-- oldest unfinished member when it is Blocked and nothing in the lane runs.
WITH promoted AS (
    UPDATE {{schema}}.jobs_state pr
    SET
        job_status_code = 10 /* JobStatusCode.Ready */,
        next_run_at_utc = GREATEST(pr.next_run_at_utc, now()),
        modified_at_utc = now(),
        version = pr.version + 1
    FROM json_to_recordset(current_setting('acta.pause_job_decision')::json) AS s (
        from_status SMALLINT, lane_id BIGINT, applied BOOLEAN)
    WHERE
        s.applied
        AND s.lane_id IS NOT NULL
        AND s.from_status IN (10 /* JobStatusCode.Ready */, 20 /* JobStatusCode.Suspended */)
        AND pr.job_status_code = 15 /* JobStatusCode.Blocked */
        AND pr.job_id = (
            SELECT m.job_id
            FROM {{schema}}.jobs_state m
            WHERE
                m.lane_id = s.lane_id
                AND m.lane_id IS NOT NULL
                AND m.job_status_code IN (
                    10 /* JobStatusCode.Ready */, 15 /* JobStatusCode.Blocked */, 20 /* JobStatusCode.Suspended */,
                    30 /* JobStatusCode.Paused */, 50 /* JobStatusCode.Executing */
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
                    10 /* JobStatusCode.Ready */, 20 /* JobStatusCode.Suspended */,
                    50 /* JobStatusCode.Executing */
                )
        )
    RETURNING pr.job_id
)
SELECT
FROM set_config('acta.pause_job_promoted', (EXISTS (SELECT 1 FROM promoted))::text, true);

INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id,
    entity_code, entity_id,
    definition_id, tenant_id, lineage_root_job_id,
    execution_number,
    event_message, actor, details_format_id, details
)
SELECT
    16 /* EventCode.JobPaused */, now(), s.namespace_id,
    4 /* EntityCode.Job */, @p_job_id,
    s.definition_id, s.tenant_id, s.lineage_root_job_id,
    s.execution_number,
    @p_event_message, @p_actor, @p_details_format_id, @p_details
FROM json_to_recordset(current_setting('acta.pause_job_decision')::json) AS s (
    namespace_id INT4, lineage_root_job_id BIGINT, definition_id INT4, tenant_id INT4, execution_number BIGINT, applied BOOLEAN)
WHERE s.applied;

SELECT
    CASE
        WHEN s.from_status IS NULL THEN 2 /* ControlAction.NotFound */
        WHEN @p_expected_version IS NOT NULL AND s.from_version <> @p_expected_version THEN 5 /* ControlAction.VersionConflict */
        -- A pause of a job already paused writes nothing, as a repeat raise does not.
        WHEN s.from_status = 30 /* JobStatusCode.Paused */ THEN 6 /* ControlAction.AlreadyInState */
        WHEN NOT s.applied THEN 3 /* ControlAction.Rejected */
        ELSE 1 /* ControlAction.Applied */
    END::SMALLINT AS action,
    CASE WHEN s.applied THEN 30 /* JobStatusCode.Paused */ ELSE s.from_status END::SMALLINT AS status,
    CASE WHEN s.applied THEN s.from_version + 1 ELSE s.from_version END AS version,
    CASE WHEN current_setting('acta.pause_job_promoted')::BOOLEAN THEN 1 ELSE 0 END::SMALLINT AS lane_promoted
FROM (SELECT 1) one
LEFT JOIN json_to_recordset(current_setting('acta.pause_job_decision')::json) AS s (
    from_status SMALLINT, from_version BIGINT, applied BOOLEAN) ON true;
