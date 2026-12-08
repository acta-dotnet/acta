namespace Acta;

/// <summary>Whether the attempt's outcome was recorded; false when the row moved since delivery selected it.</summary>
internal readonly struct UpdateAlertDeliveryResponse
{
    public readonly bool Updated;

    public UpdateAlertDeliveryResponse(bool Updated)
    {
        this.Updated = Updated;
    }
}
