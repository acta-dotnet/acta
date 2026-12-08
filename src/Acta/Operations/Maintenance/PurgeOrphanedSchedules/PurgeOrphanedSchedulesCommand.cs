namespace Acta;

/// <summary>One bounded batch of a namespace's expired orphaned or retired per-occurrence schedules.</summary>
internal sealed class PurgeOrphanedSchedulesCommand
{
    public readonly int NamespaceId;
    public readonly DateTime CutoffUtc;
    public readonly int BatchSize;

    public PurgeOrphanedSchedulesCommand(int NamespaceId, DateTime CutoffUtc, int BatchSize)
    {
        this.NamespaceId = NamespaceId;
        this.CutoffUtc = CutoffUtc;
        this.BatchSize = BatchSize;
    }
}
