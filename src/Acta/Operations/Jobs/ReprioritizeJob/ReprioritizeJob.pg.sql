-- One batch, one transaction; only the final SELECT selects a column. Lock order: the lane, then the
-- job's rows (docs/sql-internals.md, "Lane lock order"); lane_id never changes, so the
-- unlocked read that finds it is safe.
SELECT
FROM (
    SELECT l.lane_id
    FROM {{schema}}.lanes l
    WHERE l.lane_id = (SELECT r.lane_id FROM {{schema}}.jobs_state r WHERE r.job_id = @p_job_id)
    FOR UPDATE
) reprioritize_job_lock;

-- The state row as the lock found it, for the statements after this batch writes it. Read in the locking statement: a
-- job its lock did not find stays NotFound, even when its enqueue commits before the next statement.
SELECT
FROM set_config('acta.reprioritize_job_decision', COALESCE((
    SELECT json_agg(reprioritize_job_lock)::text
    FROM (
        SELECT r.job_status_code AS from_status, r.version AS from_version, r.execution_number
        FROM {{schema}}.jobs_state r
        JOIN {{schema}}.jobs j ON j.job_id = r.job_id
        WHERE r.job_id = @p_job_id
        FOR UPDATE OF r, j
    ) reprioritize_job_lock
), '[]'), true);

UPDATE {{schema}}.jobs_state AS r
SET
    job_priority_code = @p_job_priority_code,
    modified_at_utc = now(),
    version = r.version + 1
FROM json_to_recordset(current_setting('acta.reprioritize_job_decision')::json) AS s (from_status SMALLINT, from_version BIGINT)
WHERE
    r.job_id = @p_job_id
    AND (@p_expected_version IS NULL OR s.from_version = @p_expected_version)
    AND s.from_status NOT IN (100 /* JobStatusCode.Succeeded */, 200 /* JobStatusCode.Failed */, 220 /* JobStatusCode.Cancelled */);

INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id,
    entity_code, entity_id,
    definition_id, tenant_id, lineage_root_job_id,
    execution_number,
    event_message, actor, details_format_id, details
)
SELECT
    18 /* EventCode.JobReprioritized */, now(), j.namespace_id,
    4 /* EntityCode.Job */, @p_job_id,
    j.definition_id, j.tenant_id, COALESCE(j.lineage_root_job_id, j.job_id),
    s.execution_number,
    @p_event_message, @p_actor, @p_details_format_id, @p_details
FROM json_to_recordset(current_setting('acta.reprioritize_job_decision')::json) AS s (
    from_status SMALLINT, from_version BIGINT, execution_number BIGINT)
JOIN {{schema}}.jobs j ON j.job_id = @p_job_id
WHERE
    (@p_expected_version IS NULL OR s.from_version = @p_expected_version)
    AND s.from_status NOT IN (100 /* JobStatusCode.Succeeded */, 200 /* JobStatusCode.Failed */, 220 /* JobStatusCode.Cancelled */);

SELECT
    CASE
        WHEN s.from_status IS NULL THEN 2 /* ControlAction.NotFound */
        WHEN @p_expected_version IS NOT NULL AND s.from_version <> @p_expected_version THEN 5 /* ControlAction.VersionConflict */
        WHEN s.from_status IN (100 /* JobStatusCode.Succeeded */, 200 /* JobStatusCode.Failed */, 220 /* JobStatusCode.Cancelled */)
            THEN 3 /* ControlAction.Rejected */
        ELSE 1 /* ControlAction.Applied */
    END::SMALLINT AS action,
    s.from_status AS status,
    CASE
        WHEN s.from_status IS NULL THEN NULL
        WHEN @p_expected_version IS NOT NULL AND s.from_version <> @p_expected_version THEN s.from_version
        WHEN s.from_status IN (100 /* JobStatusCode.Succeeded */, 200 /* JobStatusCode.Failed */, 220 /* JobStatusCode.Cancelled */)
            THEN s.from_version
        ELSE s.from_version + 1
    END AS version
FROM (SELECT 1) one
LEFT JOIN json_to_recordset(current_setting('acta.reprioritize_job_decision')::json) AS s (
    from_status SMALLINT, from_version BIGINT) ON true;
