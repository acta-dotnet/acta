namespace Acta;

/// <summary>
/// A calendar version's forecast beside that of the version in force, over the same horizon, so an operator sees what a publication would
/// change: occurrences, windows, and the schedules that name the family, with their overdue flag.
/// </summary>
public sealed class PreviewCalendarResponse
{
    /// <summary>The calendar family's role, which says how schedules use it.</summary>
    public CalendarRoleCode Role { get; init; }

    /// <summary>The number of the version previewed.</summary>
    public long Version { get; init; }

    /// <summary>The number of the published version in force; null when none is published.</summary>
    public long? CurrentVersion { get; init; }

    /// <summary>The previewed version's next occurrences, in UTC.</summary>
    public IReadOnlyList<DateTime> OccurrencesUtc { get; init; }

    /// <summary>The next occurrences of the version in force, in UTC, to compare with.</summary>
    public IReadOnlyList<DateTime> CurrentOccurrencesUtc { get; init; }

    /// <summary>The previewed version's next windows.</summary>
    public IReadOnlyList<CalendarWindow> Windows { get; init; }

    /// <summary>The next windows of the version in force, to compare with.</summary>
    public IReadOnlyList<CalendarWindow> CurrentWindows { get; init; }

    /// <summary>The schedules that name the family, overdue ones first; the list is capped and schedulesTotal counts them all.</summary>
    public IReadOnlyList<PreviewCalendarItem> Schedules { get; init; }

    /// <summary>How many schedules name the family.</summary>
    public long SchedulesTotal { get; init; }

    /// <summary>How many of those schedules have their next occurrence already due under the version in force.</summary>
    public long OverdueTotal { get; init; }

    public PreviewCalendarResponse(
        CalendarRoleCode Role,
        long Version,
        long? CurrentVersion,
        IReadOnlyList<DateTime> OccurrencesUtc,
        IReadOnlyList<DateTime> CurrentOccurrencesUtc,
        IReadOnlyList<CalendarWindow> Windows,
        IReadOnlyList<CalendarWindow> CurrentWindows,
        IReadOnlyList<PreviewCalendarItem> Schedules,
        long SchedulesTotal,
        long OverdueTotal
    )
    {
        this.Role = Role;
        this.Version = Version;
        this.CurrentVersion = CurrentVersion;
        this.OccurrencesUtc = OccurrencesUtc;
        this.CurrentOccurrencesUtc = CurrentOccurrencesUtc;
        this.Windows = Windows;
        this.CurrentWindows = CurrentWindows;
        this.Schedules = Schedules;
        this.SchedulesTotal = SchedulesTotal;
        this.OverdueTotal = OverdueTotal;
    }
}

/// <summary>A schedule that names the family, as a publication would meet it: its path, binding, status, and overdue flag.</summary>
public sealed class PreviewCalendarItem
{
    /// <summary>The namespace of the schedule's definition.</summary>
    public string JobNamespace { get; init; }

    /// <summary>The name of the schedule's definition.</summary>
    public string JobName { get; init; }

    /// <summary>The schedule's name within its definition.</summary>
    public string ScheduleName { get; init; }

    /// <summary>The role in which the schedule names the family.</summary>
    public CalendarRoleCode Binding { get; init; }

    /// <summary>The schedule's status.</summary>
    public ScheduleStatusCode Status { get; init; }

    /// <summary>Whether the schedule's next occurrence, as the version in force placed it, is already due. A publication that retimes the schedule refuses while it is, or skips it, as its overdueDecision says.</summary>
    public bool Overdue { get; init; }

    public PreviewCalendarItem(
        string JobNamespace,
        string JobName,
        string ScheduleName,
        CalendarRoleCode Binding,
        ScheduleStatusCode Status,
        bool Overdue
    )
    {
        this.JobNamespace = JobNamespace;
        this.JobName = JobName;
        this.ScheduleName = ScheduleName;
        this.Binding = Binding;
        this.Status = Status;
        this.Overdue = Overdue;
    }
}
