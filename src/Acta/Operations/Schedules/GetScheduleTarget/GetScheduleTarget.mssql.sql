-- The schedule a path names, by the definition's key and then the schedule's; job_id is its slot, NULL for a PerOccurrence
-- definition.
SELECT
    t.schedule_id,
    t.job_id,
    n.namespace_id,
    n.namespace_status_code AS namespace_status,
    t.schedule_name,
    t.expression,
    t.time_zone_id,
    t.expression_kind_code AS expression_kind,
    st.next_occurrence_at_utc,
    t.schedule_status_code AS status,
    t.paused_until_utc,
    t.version,
    t.max_outstanding,
    st.outstanding_count,
    st.version AS state_version,
    t.interval_anchor_at_utc,
    t.availability_calendar_name,
    t.start_at_utc,
    t.end_before_utc,
    ten.tenant_status_code AS tenant_status
FROM {{schema}}.namespaces n WITH (FORCESEEK (ux_namespaces_name (namespace_name)))
INNER JOIN {{schema}}.definitions d WITH (FORCESEEK (ux_definitions_namespace_name (namespace_id, definition_name)))
    ON d.namespace_id = n.namespace_id AND d.definition_name = @p_job_name
INNER JOIN {{schema}}.schedules t WITH (FORCESEEK (ux_schedules_definition_name (definition_id, schedule_name)))
    ON t.definition_id = d.definition_id AND t.schedule_name = @p_schedule_name
INNER JOIN {{schema}}.schedules_state st WITH (FORCESEEK) ON st.schedule_id = t.schedule_id
LEFT JOIN {{schema}}.tenants ten WITH (FORCESEEK) ON ten.tenant_id = t.tenant_id
WHERE
    n.namespace_name = @p_namespace_name
    AND t.schedule_status_code <> 240 /* ScheduleStatusCode.Orphaned */
    AND d.definition_status_code <> 240 /* DefinitionStatusCode.Retired */;
