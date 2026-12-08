namespace Acta;

/// <summary>One archive as the facade received it: the family and the current version the caller saw, null for no check.</summary>
internal sealed class ArchiveCalendarCommand
{
    public readonly CalendarLookup Calendar;
    public readonly long? ExpectedCurrentVersion;
    public readonly string? ReasonMessage;
    public readonly string? Actor;

    public ArchiveCalendarCommand(CalendarLookup Calendar, long? ExpectedCurrentVersion, string? ReasonMessage, string? Actor)
    {
        this.Calendar = Calendar;
        this.ExpectedCurrentVersion = ExpectedCurrentVersion;
        this.ReasonMessage = ReasonMessage;
        this.Actor = Actor;
    }
}
