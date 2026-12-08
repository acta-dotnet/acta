namespace Acta;

/// <summary>The worker to stop, with the namespace its stop event is recorded under.</summary>
internal sealed class StopWorkerCommand
{
    public readonly int NamespaceId;
    public readonly int WorkerId;

    public StopWorkerCommand(int NamespaceId, int WorkerId)
    {
        this.NamespaceId = NamespaceId;
        this.WorkerId = WorkerId;
    }
}
