-- One batch in the caller's transaction; only the final SELECT selects a column.
-- The sys schedule lock shared, then the namespace's exclusive (docs/sql-internals.md, "Schedule lock"),
-- before any row read or write so calendar resolution, validation, and the upsert execute atomically.
SELECT FROM pg_advisory_xact_lock_shared({{schedules_lock_key}}, 1 /* NameSyntax.SystemNamespaceId */) AS prepare_upsert_schedule_lock;

SELECT
FROM {{schema}}.namespaces n, pg_advisory_xact_lock({{schedules_lock_key}}, n.namespace_id) AS prepare_upsert_schedule_lock
WHERE n.namespace_name = @p_namespace_name;

SELECT
    n.namespace_id,
    n.namespace_status_code AS namespace_status,
    d.definition_id,
    d.definition_status_code AS definition_status,
    d.scheduled_delivery_code AS scheduled_delivery,
    d.tenant_requirement_code AS tenant_requirement,
    d.input_format_id AS definition_input_format_id,
    d.default_input_format_id,
    d.deadline_seconds_effective AS deadline_seconds,
    d.lane_name,
    s.schedule_id,
    s.schedule_origin_code AS schedule_origin,
    s.schedule_status_code AS schedule_status,
    s.expression_kind_code AS expression_kind,
    s.interval_anchor_at_utc,
    s.timing_fingerprint,
    s.paused_until_utc,
    s.version AS schedule_version,
    s.max_outstanding,
    s.full_behavior_code AS full_behavior,
    s.expire_after_seconds,
    s.expire_action_code AS expire_action,
    st.next_occurrence_at_utc,
    st.evaluation_status_code AS evaluation_status,
    t.tenant_id,
    t.tenant_status_code AS tenant_status,
    (now() AT TIME ZONE 'UTC') AS now_utc
FROM {{schema}}.namespaces n
LEFT JOIN {{schema}}.definitions d ON d.namespace_id = n.namespace_id AND d.definition_name = @p_job_name
LEFT JOIN {{schema}}.schedules s ON s.definition_id = d.definition_id AND s.schedule_name = @p_schedule_name
LEFT JOIN {{schema}}.schedules_state st ON st.schedule_id = s.schedule_id
LEFT JOIN {{schema}}.tenants t ON @p_tenant_name IS NOT NULL AND t.tenant_name = @p_tenant_name
WHERE n.namespace_name = @p_namespace_name;
