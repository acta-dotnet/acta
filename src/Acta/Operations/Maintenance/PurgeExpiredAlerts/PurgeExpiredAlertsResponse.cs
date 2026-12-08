namespace Acta;

/// <summary>
/// How many alerts the batch deleted, and how many of them were undelivered: an alert aged out before delivery settled
/// is a signal an operator never got.
/// </summary>
internal readonly struct PurgeExpiredAlertsResponse
{
    public readonly int Purged;
    public readonly int Undelivered;

    public PurgeExpiredAlertsResponse(int Purged, int Undelivered)
    {
        this.Purged = Purged;
        this.Undelivered = Undelivered;
    }
}
