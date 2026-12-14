SELECT
    s.schedule_id,
    ns.namespace_name,
    s.job_id,
    j.job_ref,
    s.definition_id,
    d.definition_name,
    s.schedule_name,
    {{decode:schedule-origin:s.schedule_origin_code}} AS schedule_origin,
    s.schedule_origin_code,
    s.expression,
    s.time_zone_id,
    {{decode:schedule-expression-kind:s.expression_kind_code}} AS expression_kind,
    s.expression_kind_code,
    {{decode:misfire-strategy:s.misfire_strategy_code}} AS misfire_strategy,
    s.misfire_strategy_code,
    strftime('%Y-%m-%dT%H:%M:%fZ', s.interval_anchor_at_utc / 1000.0, 'unixepoch') AS interval_anchor_at_utc,
    {{decode:scheduled-delivery:d.scheduled_delivery_code}} AS scheduled_delivery,
    d.scheduled_delivery_code,
    s.max_outstanding,
    {{decode:schedule-full-behavior:s.full_behavior_code}} AS full_behavior,
    s.full_behavior_code,
    s.expire_after_seconds,
    {{decode:schedule-expire-action:s.expire_action_code}} AS expire_action,
    s.expire_action_code,
    s.availability_calendar_name,
    strftime('%Y-%m-%dT%H:%M:%fZ', s.start_at_utc / 1000.0, 'unixepoch') AS start_at_utc,
    strftime('%Y-%m-%dT%H:%M:%fZ', s.end_before_utc / 1000.0, 'unixepoch') AS end_before_utc,
    t.tenant_name,
    CASE
        WHEN s.input_format_id IS NULL THEN NULL
        WHEN s.input_format_id = 0 /* JobPayloadFormat.None */ THEN 'none'
        WHEN s.input_format_id = 1 /* JobPayloadFormat.Json */ THEN 'json'
        WHEN s.input_format_id = 2 /* JobPayloadFormat.Bytes */ THEN 'bytes'
        ELSE 'custom-' || CAST(s.input_format_id AS TEXT)
    END AS input_format,
    CASE WHEN s.input_format_id = 1 /* JobPayloadFormat.Json */ THEN CAST(s.input AS TEXT) END AS input_text,
    {{decode:schedule-status:s.schedule_status_code}} AS schedule_status,
    s.schedule_status_code,
    strftime('%Y-%m-%dT%H:%M:%fZ', s.paused_until_utc / 1000.0, 'unixepoch') AS paused_until_utc,
    strftime('%Y-%m-%dT%H:%M:%fZ', st.next_occurrence_at_utc / 1000.0, 'unixepoch') AS next_occurrence_at_utc,
    strftime('%Y-%m-%dT%H:%M:%fZ', st.next_evaluation_at_utc / 1000.0, 'unixepoch') AS next_evaluation_at_utc,
    {{decode:schedule-evaluation-status:st.evaluation_status_code}} AS evaluation_status,
    st.evaluation_status_code,
    st.outstanding_count,
    s.description,
    s.pause_message,
    strftime('%Y-%m-%dT%H:%M:%fZ', s.created_at_utc / 1000.0, 'unixepoch') AS created_at_utc,
    strftime('%Y-%m-%dT%H:%M:%fZ', s.modified_at_utc / 1000.0, 'unixepoch') AS modified_at_utc,
    s.version
FROM {{schema}}.schedules AS s
JOIN {{schema}}.schedules_state AS st ON st.schedule_id = s.schedule_id
JOIN {{schema}}.namespaces AS ns ON ns.namespace_id = s.namespace_id
JOIN {{schema}}.definitions AS d ON d.definition_id = s.definition_id
LEFT JOIN {{schema}}.jobs AS j ON j.job_id = s.job_id
LEFT JOIN {{schema}}.tenants AS t ON t.tenant_id = s.tenant_id
