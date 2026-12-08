namespace Acta;

/// <summary>The claimed batch in staging order, each row under the claim's token.</summary>
internal readonly struct ClaimOutboxResponse
{
    public readonly IReadOnlyList<ClaimOutboxRow> Rows;

    public ClaimOutboxResponse(IReadOnlyList<ClaimOutboxRow> Rows)
    {
        this.Rows = Rows;
    }
}
