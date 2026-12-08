namespace Acta;

/// <summary>
/// Where the next pass reads on from: the highest job id a full pass read, null when a short pass read to the end.
/// </summary>
internal sealed class CancelDefinitionJobsResponse
{
    public readonly long? NextAfterJobId;

    public CancelDefinitionJobsResponse(long? NextAfterJobId)
    {
        this.NextAfterJobId = NextAfterJobId;
    }
}
