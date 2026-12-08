namespace Acta;

/// <summary>The name of the tenant with this id, for the engine, which holds only the id.</summary>
internal sealed class GetTenantNameQuery
{
    public readonly int TenantId;

    public GetTenantNameQuery(int TenantId)
    {
        this.TenantId = TenantId;
    }
}
