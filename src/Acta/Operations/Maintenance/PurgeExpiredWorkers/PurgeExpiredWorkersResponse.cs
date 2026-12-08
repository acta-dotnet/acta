namespace Acta;

/// <summary>How many worker rows the batch deleted.</summary>
internal readonly struct PurgeExpiredWorkersResponse
{
    public readonly int Purged;

    public PurgeExpiredWorkersResponse(int Purged)
    {
        this.Purged = Purged;
    }
}
