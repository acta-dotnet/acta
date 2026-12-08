namespace Acta;

/// <summary>
/// One calendar family in a page. A shared family in the sys namespace counts the schedules of every namespace as its dependents.
/// </summary>
public sealed class ListCalendarsItem
{
    /// <summary>The namespace that holds the calendar family.</summary>
    public string JobNamespace { get; init; }

    /// <summary>The calendar family's name within its namespace.</summary>
    public string CalendarName { get; init; }

    /// <summary>The calendar family's role, which says how schedules use it.</summary>
    public CalendarRoleCode Role { get; init; }

    /// <summary>The number of the published version in force; null when none is published. The publish and the archive take it as expectedCurrentVersion, and a publish sends 0 when none is published.</summary>
    public long? CurrentVersion { get; init; }

    /// <summary>The number of the family's newest version; the draft save takes it as expectedLatestVersion.</summary>
    public long LatestVersion { get; init; }

    /// <summary>The status of the family's newest version.</summary>
    public CalendarStatusCode LatestStatus { get; init; }

    /// <summary>When the version in force was published, in UTC; null when none is published.</summary>
    public DateTime? PublishedAtUtc { get; init; }

    /// <summary>When the row last changed, in UTC.</summary>
    public DateTime ModifiedAtUtc { get; init; }

    /// <summary>How many schedules name the family, leaving out orphaned ones and those of a retired definition: the live bindings that refuse an archive, and that report evaluation errors while the family has no current version.</summary>
    public int DependentCount { get; init; }

    public ListCalendarsItem(
        string JobNamespace,
        string CalendarName,
        CalendarRoleCode Role,
        long? CurrentVersion,
        long LatestVersion,
        CalendarStatusCode LatestStatus,
        DateTime? PublishedAtUtc,
        DateTime ModifiedAtUtc,
        int DependentCount
    )
    {
        this.JobNamespace = JobNamespace;
        this.CalendarName = CalendarName;
        this.Role = Role;
        this.CurrentVersion = CurrentVersion;
        this.LatestVersion = LatestVersion;
        this.LatestStatus = LatestStatus;
        this.PublishedAtUtc = PublishedAtUtc;
        this.ModifiedAtUtc = ModifiedAtUtc;
        this.DependentCount = DependentCount;
    }
}
