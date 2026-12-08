namespace Acta;

/// <summary>A tenant's name, read by its id.</summary>
internal sealed class GetTenantNameResponse
{
    public readonly string TenantName;

    public GetTenantNameResponse(string TenantName)
    {
        this.TenantName = TenantName;
    }
}
