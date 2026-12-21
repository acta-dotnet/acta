UPDATE {{schema}}.definitions AS jd
SET
    definition_status_code = 10 /* DefinitionStatus.Active */,
    input_type_name = b.input_type_name,
    result_type_name = b.result_type_name,
    input_format_id = b.input_format_id,
    input_format_name = b.input_format_name,
    result_format_id = b.result_format_id,
    result_format_name = b.result_format_name,
    job_priority_code = b.job_priority_code,
    max_attempts = b.max_attempts,
    concurrency_limit = b.concurrency_limit,
    rate_limit = b.rate_limit,
    rate_name = b.rate_name,
    lane_name = b.lane_name,
    backoff = b.backoff,
    execution_timeout_seconds = b.execution_timeout_seconds,
    deadline_seconds = b.deadline_seconds,
    deadline_behavior_code = b.deadline_behavior_code,
    retention_seconds = b.retention_seconds,
    event_recording_code = b.event_recording_code,
    alert_profile_code = b.alert_profile_code,
    firing_failure_policy_code = b.firing_failure_policy_code,
    scheduled_delivery_code = b.scheduled_delivery_code,
    default_input_format_id = b.default_input_format_id,
    default_input = b.default_input,
    tenant_requirement_code = b.tenant_requirement_code,
    alert_channel_name = b.alert_channel_name,
    runbook_url = b.runbook_url,
    display_name = b.display_name,
    description = b.description,
    definition_hash = b.definition_hash,
    manifest = b.manifest,
    input_template_json = b.input_template_json,
    -- The definitions stamp, taken under the schedule lock and past the namespace's newest (docs/sql-internals.md,
    -- "Schedule lock").
    modified_at_utc = GREATEST(statement_timestamp(), (SELECT MAX(d.modified_at_utc) FROM {{schema}}.definitions d WHERE d.namespace_id = @p_namespace_id) + interval '1 microsecond'),
    version = jd.version + 1
FROM unnest(
    @p_d_definition_name, @p_d_job_priority_code, @p_d_max_attempts, @p_d_concurrency_limit,
    @p_d_rate_limit, @p_d_rate_name,
    @p_d_backoff,
    @p_d_execution_timeout, @p_d_deadline_seconds, @p_d_deadline_behavior, @p_d_job_retention,
    @p_d_input_type_name, @p_d_result_type_name,
    @p_d_input_format_id, @p_d_input_format_name, @p_d_result_format_id, @p_d_result_format_name,
    @p_d_event_recording_code, @p_d_alert_profile_code, @p_d_firing_failure_policy_code, @p_d_scheduled_delivery_code,
    @p_d_default_input_format_id, @p_d_default_input,
    @p_d_tenant_requirement,
    @p_d_alert_channel_name, @p_d_runbook_url, @p_d_display_name, @p_d_description, @p_d_definition_hash,
    @p_d_lane_name, @p_d_manifest, @p_d_input_template_json
) AS b(definition_name, job_priority_code, max_attempts, concurrency_limit,
    rate_limit, rate_name,
    backoff,
    execution_timeout_seconds, deadline_seconds,
    deadline_behavior_code, retention_seconds,
    input_type_name, result_type_name,
    input_format_id, input_format_name, result_format_id, result_format_name,
    event_recording_code, alert_profile_code, firing_failure_policy_code, scheduled_delivery_code,
    default_input_format_id, default_input,
    tenant_requirement_code,
    alert_channel_name, runbook_url, display_name, description, definition_hash, lane_name, manifest, input_template_json)
-- An unchanged Active row is left as it is: version and modified_at_utc stay, so no operator CAS fails and no worker
-- reloads.
WHERE
    jd.namespace_id = @p_namespace_id
    AND jd.definition_name = b.definition_name
    AND (
        jd.definition_status_code <> 10 /* DefinitionStatus.Active */
        OR jd.definition_hash IS DISTINCT FROM b.definition_hash
    );

INSERT INTO {{schema}}.definitions (
    namespace_id,
    definition_name,
    definition_status_code,
    input_type_name,
    result_type_name,
    input_format_id,
    input_format_name,
    result_format_id,
    result_format_name,
    job_priority_code,
    max_attempts,
    concurrency_limit,
    rate_limit,
    rate_name,
    lane_name,
    backoff,
    execution_timeout_seconds,
    deadline_seconds,
    deadline_behavior_code,
    retention_seconds,
    event_recording_code,
    alert_profile_code,
    firing_failure_policy_code,
    scheduled_delivery_code,
    default_input_format_id,
    default_input,
    tenant_requirement_code,
    alert_channel_name,
    runbook_url,
    display_name,
    description,
    definition_hash,
    created_deployment_version,
    created_at_utc,
    modified_at_utc,
    version,
    manifest,
    input_template_json)
SELECT
    @p_namespace_id,
    b.definition_name,
    10 /* DefinitionStatus.Active */,
    b.input_type_name,
    b.result_type_name,
    b.input_format_id,
    b.input_format_name,
    b.result_format_id,
    b.result_format_name,
    b.job_priority_code,
    b.max_attempts,
    b.concurrency_limit,
    b.rate_limit,
    b.rate_name,
    b.lane_name,
    b.backoff,
    b.execution_timeout_seconds,
    b.deadline_seconds,
    b.deadline_behavior_code,
    b.retention_seconds,
    b.event_recording_code,
    b.alert_profile_code,
    b.firing_failure_policy_code,
    b.scheduled_delivery_code,
    b.default_input_format_id,
    b.default_input,
    b.tenant_requirement_code,
    b.alert_channel_name,
    b.runbook_url,
    b.display_name,
    b.description,
    b.definition_hash,
    @p_created_deployment_version,
    statement_timestamp(),
    GREATEST(statement_timestamp(), (SELECT MAX(d.modified_at_utc) FROM {{schema}}.definitions d WHERE d.namespace_id = @p_namespace_id) + interval '1 microsecond'),
    0,
    b.manifest,
    b.input_template_json
FROM unnest(
    @p_d_definition_name, @p_d_job_priority_code, @p_d_max_attempts, @p_d_concurrency_limit,
    @p_d_rate_limit, @p_d_rate_name,
    @p_d_backoff,
    @p_d_execution_timeout, @p_d_deadline_seconds, @p_d_deadline_behavior, @p_d_job_retention,
    @p_d_input_type_name, @p_d_result_type_name,
    @p_d_input_format_id, @p_d_input_format_name, @p_d_result_format_id, @p_d_result_format_name,
    @p_d_event_recording_code, @p_d_alert_profile_code, @p_d_firing_failure_policy_code, @p_d_scheduled_delivery_code,
    @p_d_default_input_format_id, @p_d_default_input,
    @p_d_tenant_requirement,
    @p_d_alert_channel_name, @p_d_runbook_url, @p_d_display_name, @p_d_description, @p_d_definition_hash,
    @p_d_lane_name, @p_d_manifest, @p_d_input_template_json
) AS b(definition_name, job_priority_code, max_attempts, concurrency_limit,
    rate_limit, rate_name,
    backoff,
    execution_timeout_seconds, deadline_seconds,
    deadline_behavior_code, retention_seconds,
    input_type_name, result_type_name,
    input_format_id, input_format_name, result_format_id, result_format_name,
    event_recording_code, alert_profile_code, firing_failure_policy_code, scheduled_delivery_code,
    default_input_format_id, default_input,
    tenant_requirement_code,
    alert_channel_name, runbook_url, display_name, description, definition_hash, lane_name, manifest, input_template_json)
-- Only when the name is absent: the conflict clause alone takes a definitions.definition_id on every deploy for a
-- definition already there.
WHERE NOT EXISTS (
    SELECT 1
    FROM {{schema}}.definitions jd
    WHERE jd.namespace_id = @p_namespace_id AND jd.definition_name = b.definition_name
)
ON CONFLICT (namespace_id, definition_name) DO NOTHING;

SELECT b.definition_name AS def_name, jd.definition_id AS def_id
FROM unnest(@p_d_definition_name) AS b(definition_name)
INNER JOIN {{schema}}.definitions jd
    ON jd.namespace_id = @p_namespace_id AND jd.definition_name = b.definition_name;
