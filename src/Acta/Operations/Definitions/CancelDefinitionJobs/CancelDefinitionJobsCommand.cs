namespace Acta;

/// <summary>
/// One pass of a retire: the retired definition and its namespace, the job id its parked jobs are read on from, the
/// most jobs it cancels, and the retire's audit.
/// </summary>
internal sealed class CancelDefinitionJobsCommand
{
    public readonly int DefinitionId;
    public readonly int NamespaceId;
    public readonly long AfterJobId;
    public readonly int PassSize;
    public readonly string? ReasonMessage;
    public readonly string? Actor;

    public CancelDefinitionJobsCommand(
        int DefinitionId,
        int NamespaceId,
        long AfterJobId,
        int PassSize,
        string? ReasonMessage,
        string? Actor
    )
    {
        this.DefinitionId = DefinitionId;
        this.NamespaceId = NamespaceId;
        this.AfterJobId = AfterJobId;
        this.PassSize = PassSize;
        this.ReasonMessage = ReasonMessage;
        this.Actor = Actor;
    }
}
