namespace Acta;

/// <summary>What upserting a dynamic recurring schedule did, and the schedule's state after the attempt.</summary>
public sealed class UpsertScheduleResponse : IScheduleControlResponse
{
    /// <summary>What the call did: applied, already-in-state, rejected, or not-found.</summary>
    public ControlAction Action { get; init; }

    /// <summary>True when this call created a new schedule row; false when it updated an existing one or did not apply.</summary>
    public bool Created { get; init; }

    /// <summary>The schedule's status after the call; null when not found or rejected.</summary>
    public ScheduleStatusCode? Status { get; init; }

    /// <summary>When a timed pause ends, in UTC; null when not paused or paused indefinitely.</summary>
    public DateTime? PausedUntilUtc { get; init; }

    /// <summary>The schedule's next occurrence, in UTC; null when none is pending.</summary>
    public DateTime? NextOccurrenceAtUtc { get; init; }

    /// <summary>The schedule's version after the call; null when not found or rejected.</summary>
    public long? Version { get; init; }

    /// <summary>Why the upsert was refused when action is rejected; null otherwise.</summary>
    public string? Reason { get; init; }

    public UpsertScheduleResponse(
        ControlAction Action,
        bool Created,
        ScheduleStatusCode? Status,
        DateTime? PausedUntilUtc,
        DateTime? NextOccurrenceAtUtc,
        long? Version,
        string? Reason = null
    )
    {
        this.Action = Action;
        this.Created = Created;
        this.Status = Status;
        this.PausedUntilUtc = PausedUntilUtc;
        this.NextOccurrenceAtUtc = NextOccurrenceAtUtc;
        this.Version = Version;
        this.Reason = Reason;
    }
}
