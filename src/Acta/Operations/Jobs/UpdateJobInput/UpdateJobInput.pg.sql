/* A job that is not in flight and has an input takes the new one, compare-and-set when an expected version is
   given. */
/* One statement; its writes see the job's rows as its lock found them. */
/* The jobs row: FOR NO KEY UPDATE, the lock a foreign-key check passes (docs/sql-internals.md, "Job lock order"). */
WITH s AS (
    SELECT
        r.job_status_code AS from_status, r.version AS from_version, j.namespace_id, COALESCE(j.lineage_root_job_id, j.job_id) AS lineage_root_job_id, j.definition_id,
        j.tenant_id, r.execution_number, j.input_format_id AS old_format_id, octet_length(j.input) AS old_bytes,
        r.job_status_code <> 50 /* JobStatus.Executing */
        AND j.input_format_id <> 0 /* JobPayloadFormat.None */
        AND (@p_expected_version IS NULL OR r.version = @p_expected_version) AS applies
    FROM {{schema}}.jobs_state r
    JOIN {{schema}}.jobs j ON j.job_id = r.job_id
    WHERE r.job_id = @p_job_id
    FOR UPDATE OF r FOR NO KEY UPDATE OF j
),
replaced AS (
    UPDATE {{schema}}.jobs j
    SET
        input = @p_input,
        input_format_id = @p_input_format_id
    FROM s
    WHERE j.job_id = @p_job_id AND s.applies
    RETURNING 1
),
-- The input lives on jobs, the version on jobs_state: an update moves it as every other control does.
versioned AS (
    UPDATE {{schema}}.jobs_state AS r
    SET
        modified_at_utc = now(),
        version = r.version + 1
    FROM s
    WHERE r.job_id = @p_job_id AND s.applies
    RETURNING 1
),
-- The details are the operator's, plus bounded JSON metadata about the previous payload (format name and byte
-- count), never the payload itself. The writer's details are a compact JSON object, so the metadata joins it as
-- more members before its closing brace.
audit AS (
    INSERT INTO {{schema}}.events (
        event_code, created_at_utc, namespace_id,
        entity_code, entity_id,
        definition_id, tenant_id, lineage_root_job_id,
        execution_number,
        event_message, actor, details_format_id, details
    )
    SELECT
        14 /* EventCode.JobInputUpdated */, now(), s.namespace_id,
        4 /* EntityKind.Job */, @p_job_id,
        s.definition_id, s.tenant_id, s.lineage_root_job_id,
        s.execution_number,
        @p_event_message,
        @p_actor,
        CASE WHEN o.members IS NULL THEN @p_details_format_id ELSE 1 /* JobPayloadFormat.Json */ END,
        CASE
            WHEN o.members IS NULL THEN @p_details
            WHEN @p_details IS NULL THEN convert_to('{' || o.members || '}', 'UTF8')
            ELSE
                substring(@p_details FROM 1 FOR octet_length(@p_details) - 1)
                || convert_to(',' || o.members || '}', 'UTF8')
        END
    FROM s
    CROSS JOIN LATERAL (
        SELECT
            CASE WHEN s.old_format_id <> 0 /* JobPayloadFormat.None */ THEN
                '"format":"'
                || CASE s.old_format_id
                    WHEN 1 /* JobPayloadFormat.Json */ THEN 'json'
                    WHEN 2 /* JobPayloadFormat.Bytes */ THEN 'bytes'
                    ELSE 'custom-' || s.old_format_id::text
                END
                || '","bytes":' || s.old_bytes::text
            END AS members
    ) o
    WHERE s.applies
    RETURNING 1
)
SELECT
    CASE
        WHEN s.from_status IS NULL THEN 2 /* ControlAction.NotFound */
        WHEN @p_expected_version IS NOT NULL AND s.from_version <> @p_expected_version THEN 5 /* ControlAction.VersionConflict */
        WHEN NOT s.applies THEN 3 /* ControlAction.Rejected */
        ELSE 1 /* ControlAction.Applied */
    END::SMALLINT AS action,
    s.from_status AS status,
    CASE WHEN s.applies THEN s.from_version + 1 ELSE s.from_version END AS version
FROM (SELECT 1) one
LEFT JOIN s ON true;
