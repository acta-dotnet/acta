INSERT INTO {{schema}}.tenants (tenant_name, display_name, description, tenant_status_code, created_at_utc, modified_at_utc, version)
SELECT @p_tenant_name, @p_display_name, @p_description, 10 /* TenantStatus.Active */, {{now}}, {{now}}, 0
-- Only when the name is absent: the conflict clause alone takes a tenants.tenant_id on every call for a tenant
-- already there.
WHERE NOT EXISTS (SELECT 1 FROM {{schema}}.tenants t WHERE t.tenant_name = @p_tenant_name)
ON CONFLICT (tenant_name) DO NOTHING;

-- changes() counts the rows of the INSERT just above, the last write statement: 1 when this call created the tenant.
SELECT
    tenant_id,
    tenant_name,
    CASE WHEN changes() = 1 THEN 1 /* ControlAction.Applied */ ELSE 6 /* ControlAction.AlreadyInState */ END AS action
FROM {{schema}}.tenants
WHERE tenant_name = @p_tenant_name;
