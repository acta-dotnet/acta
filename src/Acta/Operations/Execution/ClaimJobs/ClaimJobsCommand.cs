namespace Acta;

/// <summary>The priority-ordered claim scan, leasing each claimed row for <c>LeaseTtlSeconds</c>.</summary>
internal sealed class ClaimJobsCommand
{
    public readonly ClaimOptions Options;
    public readonly int LeaseTtlSeconds;

    public ClaimJobsCommand(ClaimOptions Options, int LeaseTtlSeconds)
    {
        this.Options = Options;
        this.LeaseTtlSeconds = LeaseTtlSeconds;
    }
}
