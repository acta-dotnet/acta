-- One batch, one transaction; only the final SELECT selects a column. Every namespace holding a schedule for this
-- tenant is locked exclusive in id order before the tenant row and schedules_state rows (docs/sql-internals.md,
-- "Schedule lock"), so concurrent admissions cannot deadlock and active schedules leave ix_schedules_state_due.
SELECT FROM set_config('acta.suspend_tenant_ns_ids', ARRAY(
    SELECT DISTINCT s.namespace_id
    FROM {{schema}}.tenants t
    INNER JOIN {{schema}}.schedules s ON s.tenant_id = t.tenant_id
    WHERE t.tenant_name = @p_tenant_name
    ORDER BY s.namespace_id
)::TEXT, true);

SELECT
FROM unnest(current_setting('acta.suspend_tenant_ns_ids')::INT4[]) AS x (namespace_id),
    pg_advisory_xact_lock({{schedules_lock_key}}, x.namespace_id) AS suspend_tenant_lock;

-- The tenant's row is locked, then suspended, audited (in sys namespace id 1), and its schedules parked.
WITH target AS (
    SELECT t.tenant_id, t.tenant_status_code, t.version
    FROM {{schema}}.tenants t
    WHERE t.tenant_name = @p_tenant_name
    FOR UPDATE
),
changed AS (
    UPDATE {{schema}}.tenants AS t
    SET tenant_status_code = 20 /* TenantStatusCode.Suspended */, modified_at_utc = now(), version = t.version + 1
    FROM target x
    WHERE t.tenant_id = x.tenant_id AND x.tenant_status_code <> 20 /* TenantStatusCode.Suspended */
    RETURNING t.tenant_id, t.version
),
audit AS (
    INSERT INTO {{schema}}.events (
        event_code, created_at_utc, namespace_id,
        entity_code, entity_id,
        event_message, actor, details_format_id, details
    )
    SELECT
        44 /* EventCode.TenantSuspended */, now(), 1,
        6 /* EntityCode.Tenant */, c.tenant_id,
        @p_event_message, @p_actor, @p_details_format_id, @p_details
    FROM changed c
    RETURNING 1
),
parked AS (
    UPDATE {{schema}}.schedules_state AS st
    SET
        next_evaluation_at_utc = NULL,
        version = st.version + 1,
        modified_at_utc = now()
    FROM changed c
    INNER JOIN {{schema}}.schedules s ON s.tenant_id = c.tenant_id
    WHERE
        st.schedule_id = s.schedule_id
        AND s.namespace_id = ANY(current_setting('acta.suspend_tenant_ns_ids')::INT4[])
        AND st.next_evaluation_at_utc IS NOT NULL
    RETURNING st.schedule_id
)
SELECT 1 /* ControlAction.Applied */::SMALLINT AS action, c.version AS version
FROM changed c
UNION ALL
SELECT 6 /* ControlAction.AlreadyInState */::SMALLINT AS action, x.version AS version
FROM target x
WHERE x.tenant_status_code = 20 /* TenantStatusCode.Suspended */
UNION ALL
SELECT 2 /* ControlAction.NotFound */::SMALLINT AS action, NULL::BIGINT AS version
WHERE NOT EXISTS (SELECT 1 FROM target);
