namespace Acta;

/// <summary>One batch of one namespace's alerts created at or before <see cref="CutoffUtc"/>, delivered or not.</summary>
internal sealed class PurgeExpiredAlertsCommand
{
    public readonly int NamespaceId;
    public readonly DateTime CutoffUtc;
    public readonly int BatchSize;

    public PurgeExpiredAlertsCommand(int NamespaceId, DateTime CutoffUtc, int BatchSize)
    {
        this.NamespaceId = NamespaceId;
        this.CutoffUtc = CutoffUtc;
        this.BatchSize = BatchSize;
    }
}
