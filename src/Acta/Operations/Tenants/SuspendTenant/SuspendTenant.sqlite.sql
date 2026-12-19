DROP TABLE IF EXISTS temp._suspend_tenant;

-- The tenant's row is suspended and audited, and its schedules parked out of ix_schedules_state_due, only when
-- it is not suspended yet.
CREATE TEMP TABLE _suspend_tenant AS
SELECT t.tenant_id, t.tenant_status_code AS from_status, t.version AS from_version
FROM {{schema}}.tenants t
WHERE t.tenant_name = @p_tenant_name;

UPDATE {{schema}}.tenants
SET tenant_status_code = 20 /* TenantStatus.Suspended */, modified_at_utc = {{now}}, version = version + 1
WHERE
    tenant_name = @p_tenant_name
    AND tenant_status_code <> 20 /* TenantStatus.Suspended */;

INSERT INTO {{schema}}.events (
    event_code,
    created_at_utc,
    namespace_id,
    entity_code,
    entity_id,
    event_message,
    actor,
    details_format_id,
    details)
-- The audit row belongs to the sys namespace the baseline seeds (id 1) and names the tenant.
SELECT
    45 /* EventCode.TenantSuspended */,
    {{now}},
    1,
    6 /* EntityKind.Tenant */,
    s.tenant_id,
    @p_event_message,
    @p_actor,
    @p_details_format_id,
    @p_details
FROM temp._suspend_tenant s
WHERE s.from_status <> 20 /* TenantStatus.Suspended */;

UPDATE {{schema}}.schedules_state
SET
    next_evaluation_at_utc = NULL,
    version = version + 1,
    modified_at_utc = {{now}}
WHERE
    next_evaluation_at_utc IS NOT NULL
    AND schedule_id IN (
        SELECT js.schedule_id
        FROM temp._suspend_tenant s
        INNER JOIN {{schema}}.schedules js ON js.tenant_id = s.tenant_id
        WHERE s.from_status <> 20 /* TenantStatus.Suspended */
    );

SELECT
    CASE
        WHEN s.tenant_id IS NULL THEN 2 /* ControlAction.NotFound */
        WHEN s.from_status = 20 /* TenantStatus.Suspended */ THEN 6 /* ControlAction.AlreadyInState */
        ELSE 1 /* ControlAction.Applied */
    END AS action,
    CASE
        WHEN s.tenant_id IS NULL THEN NULL
        WHEN s.from_status = 20 /* TenantStatus.Suspended */ THEN s.from_version
        ELSE s.from_version + 1
    END AS version
FROM (SELECT 1) one
LEFT JOIN temp._suspend_tenant s ON 1 = 1;
