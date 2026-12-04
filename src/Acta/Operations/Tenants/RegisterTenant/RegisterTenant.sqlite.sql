INSERT INTO {{schema}}.tenants (tenant_name, display_name, description, tenant_status_code)
VALUES (@p_tenant_name, @p_display_name, @p_description, 10 /* TenantStatusCode.Active */)
ON CONFLICT (tenant_name) DO NOTHING;

-- changes() counts the rows of the INSERT just above, the last write statement: 1 when this call created the tenant.
SELECT
    tenant_id,
    tenant_name,
    CASE WHEN changes() = 1 THEN 1 /* ControlAction.Applied */ ELSE 6 /* ControlAction.AlreadyInState */ END AS action
FROM {{schema}}.tenants
WHERE tenant_name = @p_tenant_name;
