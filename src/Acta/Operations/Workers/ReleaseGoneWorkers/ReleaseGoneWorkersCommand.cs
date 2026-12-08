namespace Acta;

/// <summary>The workers whose process is gone, by id.</summary>
internal sealed class ReleaseGoneWorkersCommand
{
    public readonly int[] WorkerIds;

    public ReleaseGoneWorkersCommand(int[] WorkerIds)
    {
        this.WorkerIds = WorkerIds;
    }
}
