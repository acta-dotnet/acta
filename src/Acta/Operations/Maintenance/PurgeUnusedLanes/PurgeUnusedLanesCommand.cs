namespace Acta;

/// <summary>One batch of one namespace's lanes that no <c>jobs_state</c> row references.</summary>
internal sealed class PurgeUnusedLanesCommand
{
    public readonly int NamespaceId;
    public readonly int BatchSize;

    public PurgeUnusedLanesCommand(int NamespaceId, int BatchSize)
    {
        this.NamespaceId = NamespaceId;
        this.BatchSize = BatchSize;
    }
}
