namespace Acta;

/// <summary>How many lock rows the batch deleted.</summary>
internal readonly struct PurgeExpiredLocksResponse
{
    public readonly int Purged;

    public PurgeExpiredLocksResponse(int Purged)
    {
        this.Purged = Purged;
    }
}
