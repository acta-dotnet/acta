namespace Acta;

/// <summary>
/// <see cref="ICalendars.PublishAsync"/>: make <see cref="CandidateVersion"/> the family's current version, given the
/// current one the caller saw (0 for none, null for no check), deciding the overdue occurrences the old version left undecided.
/// </summary>
internal sealed class PublishCalendarCommand
{
    public readonly CalendarLookup Calendar;
    public readonly long CandidateVersion;
    public readonly long? ExpectedCurrentVersion;
    public readonly OverdueDecisionCode Overdue;
    public readonly string? ReasonMessage;
    public readonly string? Actor;

    public PublishCalendarCommand(
        CalendarLookup Calendar,
        long CandidateVersion,
        long? ExpectedCurrentVersion,
        OverdueDecisionCode Overdue,
        string? ReasonMessage,
        string? Actor
    )
    {
        this.Calendar = Calendar;
        this.CandidateVersion = CandidateVersion;
        this.ExpectedCurrentVersion = ExpectedCurrentVersion;
        this.Overdue = Overdue;
        this.ReasonMessage = ReasonMessage;
        this.Actor = Actor;
    }
}
