namespace Acta;

/// <summary><see cref="ITenants.RegisterAsync"/>: canonicalizes the name, checks the text fields, then one insert-or-get.</summary>
internal sealed class RegisterTenantHandler(IDbSession session)
{
    public async Task<RegisterTenantResponse> HandleAsync(RegisterTenantCommand command, CancellationToken ct)
    {
        var name = NameSyntax.Canonicalize(command.TenantName, "tenantName", NameSyntax.ExtendedMaxLength, reserveSystem: true);
        CatalogValidation.ValidateTenant(command.DisplayName, command.Description);

        return await session.ExecuteOneAsync(
            new StoreCommand("RegisterTenant"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Tenant.TenantName, name);
                cmd.Add(session.Dialect, ActaSchema.Tenant.DisplayName, command.DisplayName);
                cmd.Add(session.Dialect, ActaSchema.Tenant.Description, command.Description);
            },
            DbProjectionResolver.Resolve<RegisterTenantResponse>(),
            ct
        );
    }
}
