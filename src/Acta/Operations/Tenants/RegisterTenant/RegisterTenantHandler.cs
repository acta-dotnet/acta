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
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Tenant.TenantName, name));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Tenant.DisplayName, command.DisplayName));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Tenant.Description, command.Description));
            },
            DbProjectionResolver.Resolve<RegisterTenantResponse>(),
            ct
        );
    }
}
