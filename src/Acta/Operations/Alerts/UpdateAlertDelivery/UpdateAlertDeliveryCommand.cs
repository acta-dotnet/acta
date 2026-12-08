namespace Acta;

/// <summary>One delivery attempt's outcome for an alert, guarded by the version delivery selected it at.</summary>
internal sealed class UpdateAlertDeliveryCommand
{
    public readonly long AlertId;
    public readonly long ExpectedVersion;
    public readonly AlertDeliveryStatusCode Status;
    public readonly int RetryCount;
    public readonly DateTime? RetryAfterUtc;

    public UpdateAlertDeliveryCommand(
        long AlertId,
        long ExpectedVersion,
        AlertDeliveryStatusCode Status,
        int RetryCount,
        DateTime? RetryAfterUtc
    )
    {
        this.AlertId = AlertId;
        this.ExpectedVersion = ExpectedVersion;
        this.Status = Status;
        this.RetryCount = RetryCount;
        this.RetryAfterUtc = RetryAfterUtc;
    }
}
