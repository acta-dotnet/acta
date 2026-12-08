namespace Acta;

/// <summary>One batch of one namespace's stopped and dead workers whose last heartbeat and last event are past the cutoff.</summary>
internal sealed class PurgeExpiredWorkersCommand
{
    public readonly int NamespaceId;
    public readonly DateTime CutoffUtc;
    public readonly int BatchSize;

    public PurgeExpiredWorkersCommand(int NamespaceId, DateTime CutoffUtc, int BatchSize)
    {
        this.NamespaceId = NamespaceId;
        this.CutoffUtc = CutoffUtc;
        this.BatchSize = BatchSize;
    }
}
