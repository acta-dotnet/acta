namespace Acta;

/// <summary>
/// What archiving a calendar family's current version did. The archive is a version conflict when the current version is not the
/// one the caller named, and rejected while a schedule still names the family.
/// </summary>
public sealed class ArchiveCalendarResponse : ICalendarControlResponse
{
    /// <summary>What the call did: applied; version-conflict, when the current version is not the one the caller named; rejected, while a schedule still names the family; or not-found.</summary>
    public ControlAction Action { get; init; }

    /// <summary>The number of the family's current version: the one archived when applied, the one still in force otherwise; null when the family has no current version.</summary>
    public long? Version { get; init; }

    /// <summary>How many schedules name the family, leaving out orphaned ones and those of a retired definition.</summary>
    public int DependentCount { get; init; }

    public ArchiveCalendarResponse(ControlAction Action, long? Version, int DependentCount)
    {
        this.Action = Action;
        this.Version = Version;
        this.DependentCount = DependentCount;
    }
}
