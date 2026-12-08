namespace Acta;

/// <summary>The namespace whose alert floor to read.</summary>
internal sealed class GetAlertFloorQuery
{
    public readonly int NamespaceId;

    public GetAlertFloorQuery(int NamespaceId)
    {
        this.NamespaceId = NamespaceId;
    }
}
