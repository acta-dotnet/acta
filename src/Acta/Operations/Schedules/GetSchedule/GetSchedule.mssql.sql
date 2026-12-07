-- The schedule a path names, in any status, projected as the schedules list projects its rows.
SELECT
    s.schedule_id,
    s.job_id,
    s.definition_id,
    ns.namespace_name AS job_namespace,
    jd.definition_name AS job_name,
    s.schedule_name,
    s.expression_kind_code AS expression_kind,
    s.expression,
    s.time_zone_id,
    s.misfire_strategy_code AS misfire_strategy,
    st.next_occurrence_at_utc,
    st.next_evaluation_at_utc,
    st.evaluation_status_code AS evaluation_status,
    s.schedule_status_code AS status,
    s.paused_until_utc,
    s.created_at_utc,
    s.modified_at_utc,
    s.version,
    sj.job_ref,
    s.max_outstanding,
    st.outstanding_count,
    s.full_behavior_code AS full_behavior,
    jd.scheduled_delivery_code AS scheduled_delivery,
    s.expire_after_seconds,
    s.expire_action_code AS expire_action,
    s.availability_calendar_name,
    s.start_at_utc,
    s.end_before_utc,
    s.schedule_origin_code AS origin,
    t.tenant_name,
    CASE
        WHEN s.input_format_id IS NULL THEN NULL
        WHEN s.input_format_id = 0 /* JobPayloadFormat.None */ THEN 'none'
        WHEN s.input_format_id = 1 /* JobPayloadFormat.Json */ THEN 'json'
        WHEN s.input_format_id = 2 /* JobPayloadFormat.Bytes */ THEN 'bytes'
        ELSE CONCAT('custom-', s.input_format_id)
    END AS input_format,
    CASE
        WHEN s.input_format_id = 1 /* JobPayloadFormat.Json */
            THEN ISNULL(CAST(NULL AS VARCHAR(MAX)) COLLATE Latin1_General_100_BIN2_UTF8, s.input)
    END AS input_text
FROM {{schema}}.namespaces ns WITH (FORCESEEK (ux_namespaces_name (namespace_name)))
JOIN {{schema}}.definitions jd WITH (FORCESEEK (ux_definitions_namespace_name (namespace_id, definition_name)))
    ON jd.namespace_id = ns.namespace_id AND jd.definition_name = @p_job_name
JOIN {{schema}}.schedules s WITH (FORCESEEK (ux_schedules_definition_name (definition_id, schedule_name)))
    ON s.definition_id = jd.definition_id AND s.schedule_name = @p_schedule_name
LEFT JOIN {{schema}}.schedules_state st WITH (FORCESEEK) ON st.schedule_id = s.schedule_id
LEFT JOIN {{schema}}.jobs sj WITH (FORCESEEK) ON sj.job_id = s.job_id
LEFT JOIN {{schema}}.tenants t WITH (FORCESEEK) ON t.tenant_id = s.tenant_id
WHERE ns.namespace_name = @p_namespace_name;
