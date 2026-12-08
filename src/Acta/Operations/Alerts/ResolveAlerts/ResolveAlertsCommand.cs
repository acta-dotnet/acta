namespace Acta;

/// <summary>The job whose open failure alerts a success or a final failure resolves, and that event's execution number.</summary>
internal sealed class ResolveAlertsCommand
{
    public readonly int NamespaceId;
    public readonly long JobId;
    public readonly long SourceExecutionNumber;

    public ResolveAlertsCommand(int NamespaceId, long JobId, long SourceExecutionNumber)
    {
        this.NamespaceId = NamespaceId;
        this.JobId = JobId;
        this.SourceExecutionNumber = SourceExecutionNumber;
    }
}
