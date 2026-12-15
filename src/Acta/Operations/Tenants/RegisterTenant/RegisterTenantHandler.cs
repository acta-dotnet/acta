namespace Acta;

/// <summary>
/// <see cref="ITenants.RegisterAsync"/>: canonicalizes the name, checks the text fields, then one insert-or-get. On
/// PostgreSQL a registration that inserts the same name and commits while the statement runs leaves it no row to
/// answer, so a run that reads none runs once more and reads that tenant.
/// </summary>
internal sealed class RegisterTenantHandler(IDbSession session)
{
    public async Task<RegisterTenantResponse> HandleAsync(RegisterTenantCommand command, CancellationToken ct)
    {
        var name = NameSyntax.CanonicalizeDataName(command.TenantName, "tenantName", NameSyntax.ExtendedMaxLength, reserveSystem: true);
        CatalogValidation.ValidateTenant(command.DisplayName, command.Description);

        return await RegisterAsync(name, command, ct)
            ?? await RegisterAsync(name, command, ct)
            ?? throw new InvalidOperationException("RegisterTenant read no tenant twice; its SQL must answer one.");
    }

    private Task<RegisterTenantResponse?> RegisterAsync(string name, RegisterTenantCommand command, CancellationToken ct) =>
        session.ExecuteSingleAsync(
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
