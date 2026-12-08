namespace Acta;

/// <summary>What pausing a schedule did, and the schedule's state after the attempt.</summary>
public sealed class PauseScheduleResponse : IScheduleControlResponse
{
    /// <summary>What the call did: applied; rejected, when the time the pause would end has already passed; or not-found.</summary>
    public ControlAction Action { get; init; }

    /// <summary>The schedule's status after the call; null when the schedule was not found or the call was rejected.</summary>
    public ScheduleStatusCode? Status { get; init; }

    /// <summary>When the schedule's pause ends, in UTC; null when it is not paused or is paused until resumed.</summary>
    public DateTime? PausedUntilUtc { get; init; }

    /// <summary>The schedule's next occurrence, in UTC; null when it has none.</summary>
    public DateTime? NextOccurrenceAtUtc { get; init; }

    /// <summary>The schedule's version after the call; null when the schedule was not found.</summary>
    public long? Version { get; init; }

    public PauseScheduleResponse(
        ControlAction Action,
        ScheduleStatusCode? Status,
        DateTime? PausedUntilUtc,
        DateTime? NextOccurrenceAtUtc,
        long? Version
    )
    {
        this.Action = Action;
        this.Status = Status;
        this.PausedUntilUtc = PausedUntilUtc;
        this.NextOccurrenceAtUtc = NextOccurrenceAtUtc;
        this.Version = Version;
    }
}
