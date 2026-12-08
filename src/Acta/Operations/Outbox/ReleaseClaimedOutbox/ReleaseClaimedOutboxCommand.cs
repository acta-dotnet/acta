namespace Acta;

/// <summary>Token-CAS release of the claimed rows named back to Pending; nothing records a count or error.</summary>
internal sealed class ReleaseClaimedOutboxCommand
{
    public readonly Guid ClaimToken;
    public readonly IReadOnlyList<Guid> JobRefs;

    public ReleaseClaimedOutboxCommand(Guid ClaimToken, IReadOnlyList<Guid> JobRefs)
    {
        this.ClaimToken = ClaimToken;
        this.JobRefs = JobRefs;
    }
}
