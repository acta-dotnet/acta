namespace Acta;

/// <summary>What upserting a dynamic recurring schedule did, and the schedule's state after the attempt.</summary>
/// <param name="Action">What the call did: applied, already-in-state, rejected, or not-found.</param>
/// <param name="Created">True when this call created a new schedule row; false when it updated an existing one or did not apply.</param>
/// <param name="Status">The schedule's status after the call; null when not found or rejected.</param>
/// <param name="PausedUntilUtc">When a timed pause ends, in UTC; null when not paused or paused indefinitely.</param>
/// <param name="NextOccurrenceAtUtc">The schedule's next occurrence, in UTC; null when none is pending.</param>
/// <param name="Version">The schedule's version after the call; null when not found or rejected.</param>
/// <param name="Reason">Why the upsert was refused when action is rejected; null otherwise.</param>
public sealed record UpsertScheduleResponse(
    ControlAction Action,
    bool Created,
    ScheduleStatusCode? Status,
    DateTime? PausedUntilUtc,
    DateTime? NextOccurrenceAtUtc,
    long? Version,
    string? Reason = null
) : IScheduleControlResponse;
