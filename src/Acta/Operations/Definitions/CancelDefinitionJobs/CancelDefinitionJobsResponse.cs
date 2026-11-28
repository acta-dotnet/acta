namespace Acta;

/// <summary>
/// Where the next pass reads on from: the highest job id a full pass read, null when a short pass read to the end.
/// </summary>
internal sealed record CancelDefinitionJobsResponse(long? NextAfterJobId);
