namespace Acta;

/// <summary>The namespace whose earliest next evaluation the admitter sleeps until.</summary>
internal sealed class GetScheduleHorizonQuery
{
    public readonly int NamespaceId;

    public GetScheduleHorizonQuery(int NamespaceId)
    {
        this.NamespaceId = NamespaceId;
    }
}
