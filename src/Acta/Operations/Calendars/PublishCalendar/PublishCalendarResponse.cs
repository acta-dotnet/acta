namespace Acta;

/// <summary>
/// The outcome of a publication: applied, with the version made current and the schedules retimed; already-in-state, when the
/// candidate is already current; not-found, when the candidate is no version of the family; version-conflict, when the current
/// version is not the one the caller saw; or rejected, with the reason and the schedules holding undecided overdue occurrences.
/// </summary>
public sealed class PublishCalendarResponse : ICalendarControlResponse
{
    /// <summary>What the call did: applied, already-in-state, rejected, version-conflict, or not-found.</summary>
    public ControlAction Action { get; init; }

    /// <summary>The number of the version in force after the call: the candidate when applied or already-in-state. Otherwise the family's current version, or null: when none is published, and when the call ended before reading it, as for a candidate that does not exist, is not a draft, or is bound to more schedules than one publication retimes.</summary>
    public long? Version { get; init; }

    /// <summary>The schedules the publication retimed, each as namespace/job/schedule.</summary>
    public IReadOnlyList<string> RetimedSchedules { get; init; }

    /// <summary>The schedules that hold an overdue occurrence, each as namespace/job/schedule.</summary>
    public IReadOnlyList<string> OverdueSchedules { get; init; }

    /// <summary>Why the publication was refused, when it was.</summary>
    public string? Reason { get; init; }

    public PublishCalendarResponse(
        ControlAction Action,
        long? Version,
        IReadOnlyList<string> RetimedSchedules,
        IReadOnlyList<string> OverdueSchedules,
        string? Reason
    )
    {
        this.Action = Action;
        this.Version = Version;
        this.RetimedSchedules = RetimedSchedules;
        this.OverdueSchedules = OverdueSchedules;
        this.Reason = Reason;
    }
}
