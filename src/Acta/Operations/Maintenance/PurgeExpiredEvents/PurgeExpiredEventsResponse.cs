namespace Acta;

/// <summary>
/// How many events the batch deleted, and the last position it examined, where the next batch of the pass reads on; a
/// batch that found nothing answers the position it was given.
/// </summary>
internal readonly struct PurgeExpiredEventsResponse
{
    public readonly int Purged;
    public readonly DateTime LastCreatedUtc;
    public readonly long LastEventId;

    public PurgeExpiredEventsResponse(int Purged, DateTime LastCreatedUtc, long LastEventId)
    {
        this.Purged = Purged;
        this.LastCreatedUtc = LastCreatedUtc;
        this.LastEventId = LastEventId;
    }
}
