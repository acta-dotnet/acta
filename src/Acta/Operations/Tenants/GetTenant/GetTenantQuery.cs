namespace Acta;

/// <summary>One tenant by its key.</summary>
internal sealed class GetTenantQuery
{
    public readonly string TenantName;

    public GetTenantQuery(string TenantName)
    {
        this.TenantName = TenantName;
    }
}
