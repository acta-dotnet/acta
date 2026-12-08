namespace Acta;

/// <summary>Token-CAS reschedule of recoverable failures back to Pending with backoff.</summary>
internal sealed class RescheduleOutboxCommand
{
    public readonly Guid ClaimToken;
    public readonly IReadOnlyList<OutboxReschedule> Rows;

    public RescheduleOutboxCommand(Guid ClaimToken, IReadOnlyList<OutboxReschedule> Rows)
    {
        this.ClaimToken = ClaimToken;
        this.Rows = Rows;
    }
}
