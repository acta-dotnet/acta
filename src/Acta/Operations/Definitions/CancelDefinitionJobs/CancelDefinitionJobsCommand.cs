namespace Acta;

/// <summary>
/// One pass of a retire: the retired definition, the job id its parked jobs are read on from, the most jobs it cancels,
/// and the retire's audit.
/// </summary>
internal sealed record CancelDefinitionJobsCommand(int DefinitionId, long AfterJobId, int PassSize, string? ReasonMessage, string? Actor);
