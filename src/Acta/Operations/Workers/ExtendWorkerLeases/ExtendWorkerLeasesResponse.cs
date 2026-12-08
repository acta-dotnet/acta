namespace Acta;

/// <summary>
/// Every held execution this worker still leases, each flagged renewed or skipped, the tokens of the lock holds it
/// renewed, the namespace's newest <c>definitions.modified_at_utc</c> (null when it has no definitions), and whether
/// this call took the namespace's recovery pass, which the worker then runs.
/// </summary>
internal readonly struct ExtendWorkerLeasesResponse
{
    public readonly IReadOnlyList<ExtendWorkerLeasesLease> Leases;
    public readonly IReadOnlyList<Guid> RenewedHoldTokens;
    public readonly DateTime? DefinitionsModifiedAtUtc;
    public readonly bool RecoveryClaimed;

    public ExtendWorkerLeasesResponse(
        IReadOnlyList<ExtendWorkerLeasesLease> Leases,
        IReadOnlyList<Guid> RenewedHoldTokens,
        DateTime? DefinitionsModifiedAtUtc,
        bool RecoveryClaimed = false
    )
    {
        this.Leases = Leases;
        this.RenewedHoldTokens = RenewedHoldTokens;
        this.DefinitionsModifiedAtUtc = DefinitionsModifiedAtUtc;
        this.RecoveryClaimed = RecoveryClaimed;
    }
}
