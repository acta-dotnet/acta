namespace Acta;

/// <summary>
/// One draft as the facade received it: the family, its role, the definition JSON, and the latest version seen, null for
/// no check.
/// </summary>
internal sealed class SaveCalendarDraftCommand
{
    public readonly CalendarLookup Calendar;
    public readonly CalendarRoleCode Role;
    public readonly string Definition;
    public readonly long? ExpectedLatestVersion;
    public readonly string? ReasonMessage;
    public readonly string? Actor;

    public SaveCalendarDraftCommand(
        CalendarLookup Calendar,
        CalendarRoleCode Role,
        string Definition,
        long? ExpectedLatestVersion,
        string? ReasonMessage,
        string? Actor
    )
    {
        this.Calendar = Calendar;
        this.Role = Role;
        this.Definition = Definition;
        this.ExpectedLatestVersion = ExpectedLatestVersion;
        this.ReasonMessage = ReasonMessage;
        this.Actor = Actor;
    }
}
