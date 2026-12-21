namespace Acta;

/// <summary>The job's reset count after the reset, which the steps that follow are recorded under.</summary>
internal sealed class ResetJobStateResponse
{
    public readonly long ResetCount;

    public ResetJobStateResponse(long ResetCount)
    {
        this.ResetCount = ResetCount;
    }
}
