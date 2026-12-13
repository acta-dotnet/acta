-- One statement, so the insert and the read share a snapshot, and the read answers only when the insert wrote nothing.
-- A registration that inserts the same name and commits after that snapshot leaves both arms empty: the insert skips
-- its row and the read cannot see the other's. The handler runs the statement once more, and that run reads it.
WITH created AS (
    INSERT INTO {{schema}}.tenants (tenant_name, display_name, description, tenant_status_code, created_at_utc, modified_at_utc, version)
    SELECT @p_tenant_name, @p_display_name, @p_description, 10 /* TenantStatusCode.Active */, now(), now(), 0
    -- Only when the name is absent: the conflict clause alone takes a tenants.tenant_id on every call for a tenant
    -- already there.
    WHERE NOT EXISTS (SELECT 1 FROM {{schema}}.tenants t WHERE t.tenant_name = @p_tenant_name)
    ON CONFLICT (tenant_name) DO NOTHING
    RETURNING tenant_id, tenant_name
)

SELECT c.tenant_id, c.tenant_name, 1 /* ControlAction.Applied */::SMALLINT AS action
FROM created c
UNION ALL
SELECT t.tenant_id, t.tenant_name, 6 /* ControlAction.AlreadyInState */::SMALLINT AS action
FROM {{schema}}.tenants t
WHERE t.tenant_name = @p_tenant_name AND NOT EXISTS (SELECT 1 FROM created);
