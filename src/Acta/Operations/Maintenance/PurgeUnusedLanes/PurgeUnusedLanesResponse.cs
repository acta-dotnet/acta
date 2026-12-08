namespace Acta;

/// <summary>How many lanes the batch deleted.</summary>
internal readonly struct PurgeUnusedLanesResponse
{
    public readonly int Purged;

    public PurgeUnusedLanesResponse(int Purged)
    {
        this.Purged = Purged;
    }
}
