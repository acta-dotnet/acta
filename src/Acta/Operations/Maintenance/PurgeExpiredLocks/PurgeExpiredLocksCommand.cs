namespace Acta;

/// <summary>One batch of lock rows, of every namespace, whose expiry is at or before <see cref="CutoffUtc"/>.</summary>
internal sealed class PurgeExpiredLocksCommand
{
    public readonly DateTime CutoffUtc;
    public readonly int BatchSize;

    public PurgeExpiredLocksCommand(DateTime CutoffUtc, int BatchSize)
    {
        this.CutoffUtc = CutoffUtc;
        this.BatchSize = BatchSize;
    }
}
