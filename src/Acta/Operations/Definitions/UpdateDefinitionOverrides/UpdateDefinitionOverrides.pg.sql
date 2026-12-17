/* One batch, one transaction; only the final SELECT selects a column. The definition row is locked and updated
   only at the expected version, and its meter key comes from base columns the update leaves alone. */
/* The definition is on its meter when it has a rate, declared or overridden, before this update or after it. */

-- The namespace's schedule lock, exclusive, before any row lock (docs/sql-internals.md, "Schedule lock"): the
-- definition row and then its slot lock below, and registration writes the slot before its schedules check the row.
SELECT
FROM {{schema}}.definitions jd, pg_advisory_xact_lock({{schedules_lock_key}}, jd.namespace_id) AS update_definition_overrides_lock
WHERE jd.definition_id = @p_definition_id;

SELECT
FROM (
    SELECT jd.definition_id
    FROM {{schema}}.definitions jd
    WHERE jd.definition_id = @p_definition_id
    FOR UPDATE
) update_definition_overrides_lock;

/* The locked row as it stood before the update. */
/* The definitions stamp, taken under the schedule lock and past the namespace's newest (docs/sql-internals.md,
   "Schedule lock"). */
SELECT FROM set_config('acta.update_definition_overrides_target', COALESCE((
    SELECT json_agg(t)::text
    FROM (
        SELECT jd.namespace_id, jd.version, lower(COALESCE(jd.rate_name, jd.definition_name)) AS meter,
            (jd.rate_limit IS NOT NULL OR jd.rate_limit_override IS NOT NULL OR @p_rate_limit_override IS NOT NULL) AS metered,
            GREATEST(statement_timestamp(), (SELECT MAX(d.modified_at_utc) FROM {{schema}}.definitions d WHERE d.namespace_id = jd.namespace_id) + interval '1 microsecond') AS stamp
        FROM {{schema}}.definitions jd
        WHERE jd.definition_id = @p_definition_id
    ) t
), '[]'), true);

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
    modified_at_utc = (
        SELECT t.stamp FROM json_to_recordset(current_setting('acta.update_definition_overrides_target')::json) AS t (stamp TIMESTAMPTZ)
    ),
    version = version + 1
WHERE definition_id = @p_definition_id AND version = @p_version;

-- A definition on a meter carries every sibling that already has a rate (declared or overridden) on the same
-- effective key with it, so the meter never carries two rates and the last write wins for every participant. One
-- with no rate only shares the key's name, and its update leaves the meter's override alone.
UPDATE {{schema}}.definitions sib
SET
    rate_limit_override = @p_rate_limit_override,
    modified_at_utc = t.stamp,
    version = sib.version + 1
FROM json_to_recordset(current_setting('acta.update_definition_overrides_target')::json)
    AS t (namespace_id INT4, version BIGINT, meter VARCHAR, metered BOOLEAN, stamp TIMESTAMPTZ)
WHERE
    t.version = @p_version
    AND t.metered
    AND sib.namespace_id = t.namespace_id
    AND sib.definition_id <> @p_definition_id
    AND (sib.rate_limit IS NOT NULL OR sib.rate_limit_override IS NOT NULL)
    AND lower(COALESCE(sib.rate_name, sib.definition_name)) = t.meter;

-- The slot's priority follows between firings: an Idle slot takes the new effective priority here, and one an
-- attempt or an operator holds keeps its own until a deploy finds it Idle.
UPDATE {{schema}}.jobs_state js
SET
    job_priority_code = jd.job_priority_code_effective,
    modified_at_utc = now(),
    version = js.version + 1
FROM {{schema}}.definitions jd
INNER JOIN json_to_recordset(current_setting('acta.update_definition_overrides_target')::json) AS t (version BIGINT)
    ON t.version = @p_version
INNER JOIN {{schema}}.jobs j ON j.definition_id = jd.definition_id AND j.job_kind_code = 20 /* JobKind.Permanent */
WHERE
    jd.definition_id = @p_definition_id
    AND js.job_id = j.job_id
    AND js.job_status_code = 40 /* JobStatus.Idle */
    AND js.job_priority_code <> jd.job_priority_code_effective;

-- A recurring job's slot is one long-lived job, so it takes the new event recording here, at once, rather than at the
-- next deploy's registration; an ordinary job keeps the recording it was enqueued with.
-- It is written after the slot's state row (docs/sql-internals.md, "Job lock order").
UPDATE {{schema}}.jobs j
SET event_recording_code = jd.event_recording_code_effective
FROM {{schema}}.definitions jd
INNER JOIN json_to_recordset(current_setting('acta.update_definition_overrides_target')::json) AS t (version BIGINT)
    ON t.version = @p_version
WHERE
    jd.definition_id = @p_definition_id
    AND j.definition_id = jd.definition_id
    AND j.job_kind_code = 20 /* JobKind.Permanent */
    AND j.event_recording_code <> jd.event_recording_code_effective;

INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id,
    entity_code, entity_id,
    definition_id,
    event_message, actor, details_format_id, details
)
SELECT
    6 /* EventCode.DefinitionOverridesUpdated */, now(), t.namespace_id,
    3 /* EntityKind.Definition */, @p_definition_id,
    @p_definition_id,
    @p_event_message, @p_actor, @p_details_format_id, @p_details
FROM json_to_recordset(current_setting('acta.update_definition_overrides_target')::json) AS t (namespace_id INT4, version BIGINT)
WHERE t.version = @p_version;

SELECT
    CASE
        WHEN t.namespace_id IS NULL THEN 2 /* DefinitionOverrideAction.NotFound */
        WHEN t.version <> @p_version THEN 3 /* DefinitionOverrideAction.VersionConflict */
        ELSE 1 /* DefinitionOverrideAction.Applied */
    END::SMALLINT AS action,
    CASE WHEN t.version = @p_version THEN t.version + 1 ELSE t.version END AS version
FROM (SELECT 1) one
LEFT JOIN json_to_recordset(current_setting('acta.update_definition_overrides_target')::json) AS t (namespace_id INT4, version BIGINT)
    ON true;
