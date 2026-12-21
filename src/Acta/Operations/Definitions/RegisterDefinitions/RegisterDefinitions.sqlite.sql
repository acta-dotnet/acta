UPDATE {{schema}}.definitions AS jd
SET
    definition_status_code = 10 /* DefinitionStatus.Active */,
    input_type_name = json_extract(d.value, '$.input_type_name'),
    result_type_name = json_extract(d.value, '$.result_type_name'),
    input_format_id = json_extract(d.value, '$.input_format_id'),
    input_format_name = json_extract(d.value, '$.input_format_name'),
    result_format_id = json_extract(d.value, '$.result_format_id'),
    result_format_name = json_extract(d.value, '$.result_format_name'),
    job_priority_code = json_extract(d.value, '$.job_priority_code'),
    max_attempts = json_extract(d.value, '$.max_attempts'),
    concurrency_limit = json_extract(d.value, '$.concurrency_limit'),
    rate_limit = json_extract(d.value, '$.rate_limit'),
    rate_name = json_extract(d.value, '$.rate_name'),
    lane_name = json_extract(d.value, '$.lane_name'),
    backoff = json_extract(d.value, '$.backoff'),
    execution_timeout_seconds = json_extract(d.value, '$.execution_timeout_seconds'),
    deadline_seconds = json_extract(d.value, '$.deadline_seconds'),
    deadline_behavior_code = json_extract(d.value, '$.deadline_behavior_code'),
    retention_seconds = json_extract(d.value, '$.retention_seconds'),
    event_recording_code = json_extract(d.value, '$.event_recording_code'),
    alert_profile_code = json_extract(d.value, '$.alert_profile_code'),
    firing_failure_policy_code = json_extract(d.value, '$.firing_failure_policy_code'),
    scheduled_delivery_code = json_extract(d.value, '$.scheduled_delivery_code'),
    default_input_format_id = json_extract(d.value, '$.default_input_format_id'),
    default_input = CASE
        WHEN json_extract(d.value, '$.default_input_format_id') <> 0 /* JobPayloadFormat.None */
            THEN COALESCE(substr(@p_default_inputs, json_extract(d.value, '$.default_input_at'), json_extract(d.value, '$.default_input_length')), X'')
    END,
    tenant_requirement_code = json_extract(d.value, '$.tenant_requirement_code'),
    alert_channel_name = json_extract(d.value, '$.alert_channel_name'),
    runbook_url = json_extract(d.value, '$.runbook_url'),
    display_name = json_extract(d.value, '$.display_name'),
    description = json_extract(d.value, '$.description'),
    definition_hash = json_extract(d.value, '$.definition_hash'),
    manifest = json_extract(d.value, '$.manifest'),
    input_template_json = json_extract(d.value, '$.input_template_json'),
    -- The definitions stamp, past the namespace's newest (docs/sql-internals.md, "Schedule lock").
    modified_at_utc = MAX({{now}}, COALESCE((SELECT MAX(x.modified_at_utc) FROM {{schema}}.definitions x WHERE x.namespace_id = @p_namespace_id), 0) + 1),
    version = jd.version + 1
FROM json_each(@p_definitions) d
WHERE
    -- The id is looked up from the batch's row, which keeps the batch the outer loop, one index seek per name: joined
    -- on the name, the planner walks the namespace's definitions and re-reads the whole JSON batch for each.
    jd.definition_id = (
        SELECT named.definition_id
        FROM {{schema}}.definitions named
        WHERE named.namespace_id = @p_namespace_id AND named.definition_name = json_extract(d.value, '$.definition_name')
    )
    -- An unchanged Active row is left as it is: version and modified_at_utc stay, so no operator CAS fails and no
    -- worker reloads.
    AND (
        jd.definition_status_code <> 10 /* DefinitionStatus.Active */
        OR jd.definition_hash IS NOT json_extract(d.value, '$.definition_hash')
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
    json_extract(d.value, '$.definition_name'),
    10 /* DefinitionStatus.Active */,
    json_extract(d.value, '$.input_type_name'),
    json_extract(d.value, '$.result_type_name'),
    json_extract(d.value, '$.input_format_id'),
    json_extract(d.value, '$.input_format_name'),
    json_extract(d.value, '$.result_format_id'),
    json_extract(d.value, '$.result_format_name'),
    json_extract(d.value, '$.job_priority_code'),
    json_extract(d.value, '$.max_attempts'),
    json_extract(d.value, '$.concurrency_limit'),
    json_extract(d.value, '$.rate_limit'),
    json_extract(d.value, '$.rate_name'),
    json_extract(d.value, '$.lane_name'),
    json_extract(d.value, '$.backoff'),
    json_extract(d.value, '$.execution_timeout_seconds'),
    json_extract(d.value, '$.deadline_seconds'),
    json_extract(d.value, '$.deadline_behavior_code'),
    json_extract(d.value, '$.retention_seconds'),
    json_extract(d.value, '$.event_recording_code'),
    json_extract(d.value, '$.alert_profile_code'),
    json_extract(d.value, '$.firing_failure_policy_code'),
    json_extract(d.value, '$.scheduled_delivery_code'),
    json_extract(d.value, '$.default_input_format_id'),
    CASE
        WHEN json_extract(d.value, '$.default_input_format_id') <> 0 /* JobPayloadFormat.None */
            THEN COALESCE(substr(@p_default_inputs, json_extract(d.value, '$.default_input_at'), json_extract(d.value, '$.default_input_length')), X'')
    END,
    json_extract(d.value, '$.tenant_requirement_code'),
    json_extract(d.value, '$.alert_channel_name'),
    json_extract(d.value, '$.runbook_url'),
    json_extract(d.value, '$.display_name'),
    json_extract(d.value, '$.description'),
    json_extract(d.value, '$.definition_hash'),
    @p_created_deployment_version,
    {{now}},
    MAX({{now}}, COALESCE((SELECT MAX(x.modified_at_utc) FROM {{schema}}.definitions x WHERE x.namespace_id = @p_namespace_id), 0) + 1),
    0,
    json_extract(d.value, '$.manifest'),
    json_extract(d.value, '$.input_template_json')
FROM json_each(@p_definitions) d
-- Only when the name is absent: the conflict clause alone takes a definitions.definition_id on every deploy for a
-- definition already there.
WHERE NOT EXISTS (
    SELECT 1
    FROM {{schema}}.definitions jd
    WHERE jd.namespace_id = @p_namespace_id AND jd.definition_name = json_extract(d.value, '$.definition_name')
)
ON CONFLICT (namespace_id, definition_name) DO NOTHING;

-- CROSS JOIN keeps the batch the outer loop, one index seek per name: a plain join lets the planner walk the
-- namespace's definitions and re-read the whole JSON batch for each.
SELECT json_extract(d.value, '$.definition_name') AS def_name, jd.definition_id AS def_id
FROM json_each(@p_definitions) d
CROSS JOIN {{schema}}.definitions jd
    ON jd.namespace_id = @p_namespace_id
    AND jd.definition_name = json_extract(d.value, '$.definition_name');
