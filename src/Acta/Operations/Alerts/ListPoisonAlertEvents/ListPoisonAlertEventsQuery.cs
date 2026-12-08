namespace Acta;

/// <summary>The skipped events to read back for a replay, as the <see cref="GetAlertFloorResponse"/> JSON names them.</summary>
internal sealed class ListPoisonAlertEventsQuery
{
    public readonly int NamespaceId;
    public readonly string PoisonJson;

    public ListPoisonAlertEventsQuery(int NamespaceId, string PoisonJson)
    {
        this.NamespaceId = NamespaceId;
        this.PoisonJson = PoisonJson;
    }
}
