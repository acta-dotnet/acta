namespace Acta;

/// <summary><see cref="ITenants.GetAsync"/>: canonicalizes the name, then one point read.</summary>
internal sealed class GetTenantHandler(IDbSession session)
{
    public Task<GetTenantResponse?> HandleAsync(GetTenantQuery query, CancellationToken ct)
    {
        var name = NameSyntax.Canonicalize(query.TenantName, "tenantName", NameSyntax.ExtendedMaxLength);

        return session.QuerySingleAsync(
            "GetTenant",
            cmd => cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Tenant.TenantName, name)),
            DbProjectionResolver.Resolve<GetTenantResponse>(),
            ct
        );
    }
}
