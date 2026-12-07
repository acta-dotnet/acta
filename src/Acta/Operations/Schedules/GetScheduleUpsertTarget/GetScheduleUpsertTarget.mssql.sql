SET NOCOUNT ON;
SET XACT_ABORT ON;

-- Runs in the caller's transaction, which owns the application locks below and ends them.
DECLARE @ns_id INT;
DECLARE @lock_result INT;
DECLARE @lock_resource NVARCHAR(255);

SELECT @ns_id = n.namespace_id
FROM {{schema}}.namespaces n WITH (FORCESEEK (ux_namespaces_name (namespace_name)))
WHERE n.namespace_name = @p_namespace_name;

IF @ns_id IS NOT NULL
    BEGIN
        -- The sys schedule lock shared, then the namespace's exclusive (docs/sql-internals.md, "Schedule lock"),
        -- before any row read or write so calendar resolution, validation, and the upsert execute atomically.
        SET @lock_resource = N'{{schema}}.schedules.1';
        EXEC @lock_result = sys.sp_getapplock @lock_resource, 'Shared', 'Transaction', -1;
        IF @lock_result < 0
            THROW 51205, 'ACTA:SCHEDULE_LOCK:The namespace schedule lock was not granted (deadlock victim or cancelled).', 1;

        SET @lock_resource = N'{{schema}}.schedules.' + CAST(@ns_id AS NVARCHAR(12));
        EXEC @lock_result = sys.sp_getapplock @lock_resource, 'Exclusive', 'Transaction', -1;
        IF @lock_result < 0
            THROW 51205, 'ACTA:SCHEDULE_LOCK:The namespace schedule lock was not granted (deadlock victim or cancelled).', 1;
    END;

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
    SYSUTCDATETIME() AS now_utc
FROM {{schema}}.namespaces n WITH (FORCESEEK)
LEFT JOIN {{schema}}.definitions d WITH (FORCESEEK (ux_definitions_namespace_name (namespace_id, definition_name)))
    ON d.namespace_id = n.namespace_id AND d.definition_name = @p_job_name
LEFT JOIN {{schema}}.schedules s WITH (FORCESEEK (ux_schedules_definition_name (definition_id, schedule_name)))
    ON s.definition_id = d.definition_id AND s.schedule_name = @p_schedule_name
LEFT JOIN {{schema}}.schedules_state st WITH (FORCESEEK) ON st.schedule_id = s.schedule_id
LEFT JOIN {{schema}}.tenants t WITH (FORCESEEK (ux_tenants_name (tenant_name)))
    ON @p_tenant_name IS NOT NULL AND t.tenant_name = @p_tenant_name
WHERE n.namespace_id = @ns_id;
