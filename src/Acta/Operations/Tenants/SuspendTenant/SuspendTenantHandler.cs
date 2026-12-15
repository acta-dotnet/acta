namespace Acta;

/// <summary><see cref="ITenants.SuspendAsync"/>: canonicalizes the name and stamps the operator; the SQL does the rest.</summary>
internal sealed class SuspendTenantHandler(IDbSession session)
{
    public async Task<SuspendTenantResponse> HandleAsync(SuspendTenantCommand command, CancellationToken ct)
    {
        var name = NameSyntax.CanonicalizeDataName(command.TenantName, "tenantName", NameSyntax.ExtendedMaxLength, reserveSystem: true);

        return await session.ExecuteOneAsync(
            new StoreCommand("SuspendTenant"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Tenant.TenantName, name);
                cmd.AddOperatorAudit(session.Dialect, command.Actor, command.ReasonMessage);
            },
            DbProjectionResolver.Resolve<SuspendTenantResponse>(),
            ct
        );
    }
}
