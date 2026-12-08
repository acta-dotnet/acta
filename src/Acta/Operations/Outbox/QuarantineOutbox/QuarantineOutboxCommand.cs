namespace Acta;

/// <summary>
/// Token-CAS transition of claimed rows to Quarantined, one <see cref="OutboxQuarantine"/> per row so a
/// coalesced group can partially quarantine: each row records its own consumed failure count and error.
/// </summary>
internal sealed class QuarantineOutboxCommand
{
    public readonly Guid ClaimToken;
    public readonly IReadOnlyList<OutboxQuarantine> Rows;

    public QuarantineOutboxCommand(Guid ClaimToken, IReadOnlyList<OutboxQuarantine> Rows)
    {
        this.ClaimToken = ClaimToken;
        this.Rows = Rows;
    }
}
