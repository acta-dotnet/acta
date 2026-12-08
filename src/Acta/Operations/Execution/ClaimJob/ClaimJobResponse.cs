namespace Acta;

/// <summary>The claimed job, or none.</summary>
internal sealed class ClaimJobResponse
{
    public readonly IReadOnlyList<ClaimedJob> Jobs;

    public ClaimJobResponse(IReadOnlyList<ClaimedJob> Jobs)
    {
        this.Jobs = Jobs;
    }

    public static readonly ClaimJobResponse Empty = new([]);
}
