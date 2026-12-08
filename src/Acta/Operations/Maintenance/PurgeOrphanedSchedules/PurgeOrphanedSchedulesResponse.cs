namespace Acta;

/// <summary>Rows deleted by one <see cref="PurgeOrphanedSchedulesCommand"/> batch.</summary>
internal readonly struct PurgeOrphanedSchedulesResponse
{
    public readonly int Purged;

    public PurgeOrphanedSchedulesResponse(int Purged)
    {
        this.Purged = Purged;
    }
}
