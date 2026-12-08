namespace Acta;

/// <summary>The alerts due for delivery.</summary>
internal sealed class ListDeliverableAlertsResponse
{
    public IReadOnlyList<DeliverableAlert> Alerts { get; init; }

    public ListDeliverableAlertsResponse(IReadOnlyList<DeliverableAlert> Alerts)
    {
        this.Alerts = Alerts;
    }
}
