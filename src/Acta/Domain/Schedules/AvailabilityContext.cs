namespace Acta;

/// <summary>
/// What an availability calendar is asked: the UTC instant to find the window at or after (inclusive, so a firing
/// exactly at an opening is kept), and the schedule's zone for kinds whose windows are local.
/// </summary>
internal readonly struct AvailabilityContext
{
    public readonly DateTime AtOrAfterUtc;
    public readonly TimeZoneInfo TimeZone;

    public AvailabilityContext(DateTime AtOrAfterUtc, TimeZoneInfo TimeZone)
    {
        this.AtOrAfterUtc = AtOrAfterUtc;
        this.TimeZone = TimeZone;
    }
}
