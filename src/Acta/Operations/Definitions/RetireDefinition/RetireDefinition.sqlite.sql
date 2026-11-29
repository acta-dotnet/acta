-- The retire's first transaction: the definition, its permanent job and its schedules. Its parked jobs are cancelled
-- after it, in passes (CancelDefinitionJobs).
DROP TABLE IF EXISTS temp._retire_definition;

CREATE TEMP TABLE _retire_definition AS
SELECT jd.definition_id, jd.namespace_id, jd.definition_status_code, jd.version
FROM {{schema}}.definitions jd
WHERE jd.definition_id = @p_definition_id;

-- A permanent slot is left inert, not cancelled, so a build that registers the definition again finds it ready
-- to fire: a queued firing settles below and the slot returns to Idle, a paused one keeps its hold, and one an attempt
-- still runs lands as it would.
DROP TABLE IF EXISTS temp._retire_slots;

CREATE TEMP TABLE _retire_slots AS
SELECT r.job_id
FROM {{schema}}.jobs j
JOIN {{schema}}.jobs_state r ON r.job_id = j.job_id
WHERE
    j.definition_id IN (
        SELECT s.definition_id
        FROM temp._retire_definition s
        WHERE s.version = @p_version AND s.definition_status_code <> 240 /* DefinitionStatusCode.Retired */
    )
    AND j.job_kind_code = 20 /* JobKindCode.Permanent */
    AND r.job_status_code IN (
        10 /* JobStatusCode.Ready */, 15 /* JobStatusCode.Blocked */, 20 /* JobStatusCode.Suspended */, 30 /* JobStatusCode.Paused */
    );

UPDATE {{schema}}.definitions
SET
    definition_status_code = 240 /* DefinitionStatusCode.Retired */,
    -- Past the namespace's newest stamp (docs/sql-internals.md, "Schedule lock").
    modified_at_utc = MAX({{now}}, COALESCE((SELECT MAX(d.modified_at_utc) FROM {{schema}}.definitions d WHERE d.namespace_id = (SELECT x.namespace_id FROM {{schema}}.definitions x WHERE x.definition_id = @p_definition_id)), 0) + 1),
    version = version + 1
WHERE
    definition_id = @p_definition_id
    AND version = @p_version
    AND definition_status_code <> 240 /* DefinitionStatusCode.Retired */;

UPDATE {{schema}}.jobs_state
SET
    job_status_code = 40 /* JobStatusCode.Idle */,
    next_run_at_utc = NULL,
    modified_at_utc = {{now}},
    version = version + 1
WHERE
    job_id IN (SELECT rs.job_id FROM temp._retire_slots rs)
    AND job_status_code <> 30 /* JobStatusCode.Paused */;

-- The slot's outstanding firing settles with the retire. A slot holds no schedule's capacity, so no count moves.
UPDATE {{schema}}.checkpoints
SET
    checkpoint_status_code = 220 /* CheckpointStatusCode.Cancelled */,
    execution_number = NULL,
    modified_at_utc = {{now}},
    version = version + 1
WHERE
    checkpoint_kind_code = 60 /* CheckpointKindCode.Firing */
    AND checkpoint_name = 'sys.firing'
    AND checkpoint_status_code = 10 /* CheckpointStatusCode.Pending */
    AND job_id IN (SELECT rs.job_id FROM temp._retire_slots rs);

-- The schedules lose their timing fingerprint, so a build that registers the definition again retimes them from
-- now, as it would a changed declaration.
UPDATE {{schema}}.schedules
SET
    timing_fingerprint = 'retired',
    modified_at_utc = {{now}},
    version = version + 1
WHERE definition_id IN (
    SELECT s.definition_id
    FROM temp._retire_definition s
    WHERE s.version = @p_version AND s.definition_status_code <> 240 /* DefinitionStatusCode.Retired */
);

UPDATE {{schema}}.schedules_state AS st
SET
    next_occurrence_at_utc = NULL,

    next_evaluation_at_utc = NULL,

    evaluation_status_code = 30 /* ScheduleEvaluationStatusCode.Exhausted */,

    version = st.version + 1,
    modified_at_utc = {{now}}
FROM {{schema}}.schedules s
WHERE
    st.schedule_id = s.schedule_id
    AND s.definition_id IN (
        SELECT d.definition_id
        FROM temp._retire_definition d
        WHERE d.version = @p_version AND d.definition_status_code <> 240 /* DefinitionStatusCode.Retired */
    );

INSERT INTO {{schema}}.events (
    event_code,
    created_at_utc,
    namespace_id,
    entity_code,
    entity_id,
    definition_id,
    event_message,
    actor,
    details_format_id,
    details)
SELECT
    7 /* EventCode.DefinitionRetired */,
    {{now}},
    s.namespace_id,
    3 /* EntityCode.Definition */,
    s.definition_id,
    s.definition_id,
    @p_event_message,
    @p_actor,
    @p_details_format_id,
    @p_details
FROM temp._retire_definition s
WHERE s.version = @p_version AND s.definition_status_code <> 240 /* DefinitionStatusCode.Retired */;

SELECT
    CASE
        WHEN s.definition_id IS NULL THEN 2 /* DefinitionOverrideAction.NotFound */
        WHEN s.version <> @p_version THEN 3 /* DefinitionOverrideAction.VersionConflict */
        ELSE 1 /* DefinitionOverrideAction.Applied */
    END AS action,
    CASE
        WHEN s.version = @p_version AND s.definition_status_code <> 240 /* DefinitionStatusCode.Retired */ THEN s.version + 1
        ELSE s.version
    END AS version,
    s.namespace_id AS namespace_id
FROM (SELECT @p_definition_id AS qid) q
LEFT JOIN temp._retire_definition s ON s.definition_id = q.qid;
