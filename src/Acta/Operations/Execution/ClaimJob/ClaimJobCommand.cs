namespace Acta;

/// <summary>One claim: the Ready job <c>JobId</c> names, or the next one by the scan when it is null.</summary>
internal sealed class ClaimJobCommand
{
    public readonly ClaimOptions Options;
    public readonly int LeaseTtlSeconds;
    public readonly long? JobId;

    public ClaimJobCommand(ClaimOptions Options, int LeaseTtlSeconds, long? JobId)
    {
        this.Options = Options;
        this.LeaseTtlSeconds = LeaseTtlSeconds;
        this.JobId = JobId;
    }
}
