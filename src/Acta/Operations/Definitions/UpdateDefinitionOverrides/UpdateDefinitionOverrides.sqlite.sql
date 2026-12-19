DROP TABLE IF EXISTS temp._update_definition_overrides;

CREATE TEMP TABLE _update_definition_overrides AS
SELECT jd.definition_id, jd.namespace_id, jd.version, LOWER(COALESCE(jd.rate_name, jd.definition_name)) AS meter,
    -- The definition is on its meter when it has a rate, declared or overridden, before this update or after it.
    (jd.rate_limit IS NOT NULL OR jd.rate_limit_override IS NOT NULL OR @p_rate_limit_override IS NOT NULL) AS metered
FROM {{schema}}.definitions jd
WHERE jd.definition_id = @p_definition_id;

UPDATE {{schema}}.definitions
SET
    job_priority_code_override = @p_job_priority_code_override,
    max_attempts_override = @p_max_attempts_override,
    concurrency_limit_override = @p_concurrency_limit_override,
    rate_limit_override = @p_rate_limit_override,
    backoff_override = @p_backoff_override,
    execution_timeout_seconds_override = @p_execution_timeout_seconds_override,
    deadline_seconds_override = @p_deadline_seconds_override,
    deadline_behavior_code_override = @p_deadline_behavior_code_override,
    retention_seconds_override = @p_retention_seconds_override,
    event_recording_code_override = @p_event_recording_code_override,
    alert_profile_code_override = @p_alert_profile_code_override,
    alert_channel_name_override = @p_alert_channel_name_override,
    runbook_url_override = @p_runbook_url_override,
    display_name_override = @p_display_name_override,
    description_override = @p_description_override,
    -- The definitions stamp, past the namespace's newest (docs/sql-internals.md, "Schedule lock").
    modified_at_utc = MAX({{now}}, COALESCE((SELECT MAX(d.modified_at_utc) FROM {{schema}}.definitions d WHERE d.namespace_id = (SELECT x.namespace_id FROM {{schema}}.definitions x WHERE x.definition_id = @p_definition_id)), 0) + 1),
    version = version + 1
WHERE definition_id = @p_definition_id AND version = @p_version;

/* A definition on a meter carries every sibling that already has a rate (declared or overridden) on the same
   effective key with it, so the meter never carries two rates and the last write wins for every participant. One
   with no rate only shares the key's name, and its update leaves the meter's override alone. */
/* This batch has no early return, so the version is re-checked against the pre-write snapshot. */
UPDATE {{schema}}.definitions
SET
    rate_limit_override = @p_rate_limit_override,
    modified_at_utc = (SELECT d.modified_at_utc FROM {{schema}}.definitions d WHERE d.definition_id = @p_definition_id),
    version = version + 1
WHERE
    definition_id <> @p_definition_id
    AND (rate_limit IS NOT NULL OR rate_limit_override IS NOT NULL)
    AND namespace_id = (SELECT s.namespace_id FROM temp._update_definition_overrides s)
    AND LOWER(COALESCE(rate_name, definition_name)) = (
        SELECT s.meter FROM temp._update_definition_overrides s WHERE s.version = @p_version AND s.metered
    );

-- The slot's priority follows between firings: an Idle slot takes the new effective priority here, and one an
-- attempt or an operator holds keeps its own until a deploy finds it Idle.
UPDATE {{schema}}.jobs_state
SET
    job_priority_code = (
        SELECT jd.job_priority_code_effective FROM {{schema}}.definitions jd WHERE jd.definition_id = @p_definition_id
    ),
    modified_at_utc = {{now}},
    version = version + 1
WHERE
    job_status_code = 40 /* JobStatus.Idle */
    AND job_id IN (
        SELECT j.job_id FROM {{schema}}.jobs j
        WHERE j.definition_id = @p_definition_id AND j.job_kind_code = 20 /* JobKind.Permanent */
    )
    AND job_priority_code IS NOT (
        SELECT jd.job_priority_code_effective FROM {{schema}}.definitions jd WHERE jd.definition_id = @p_definition_id
    )
    AND EXISTS (SELECT 1 FROM temp._update_definition_overrides s WHERE s.version = @p_version);

-- A recurring job's slot is one long-lived job, so it takes the new event recording here, at once, rather than at the
-- next deploy's registration; an ordinary job keeps the recording it was enqueued with.
-- It is written after the slot's state row (docs/sql-internals.md, "Job lock order").
UPDATE {{schema}}.jobs
SET event_recording_code = (
    SELECT jd.event_recording_code_effective FROM {{schema}}.definitions jd WHERE jd.definition_id = @p_definition_id
)
WHERE
    definition_id = @p_definition_id
    AND job_kind_code = 20 /* JobKind.Permanent */
    AND event_recording_code IS NOT (
        SELECT jd.event_recording_code_effective FROM {{schema}}.definitions jd WHERE jd.definition_id = @p_definition_id
    )
    AND EXISTS (SELECT 1 FROM temp._update_definition_overrides s WHERE s.version = @p_version);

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
    6 /* EventCode.DefinitionOverridesUpdated */,
    {{now}},
    s.namespace_id,
    3 /* EntityKind.Definition */,
    s.definition_id,
    s.definition_id,
    @p_event_message,
    @p_actor,
    @p_details_format_id,
    @p_details
FROM temp._update_definition_overrides s
WHERE s.version = @p_version;

SELECT
    CASE
        WHEN s.definition_id IS NULL THEN 2 /* DefinitionOverrideAction.NotFound */
        WHEN s.version <> @p_version THEN 3 /* DefinitionOverrideAction.VersionConflict */
        ELSE 1 /* DefinitionOverrideAction.Applied */
    END AS action,
    CASE WHEN s.version = @p_version THEN s.version + 1 ELSE s.version END AS version
FROM (SELECT @p_definition_id AS qid) q
LEFT JOIN temp._update_definition_overrides s ON s.definition_id = q.qid;
