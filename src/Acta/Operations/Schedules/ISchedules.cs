namespace Acta;

/// <summary>
/// Schedules domain: operator pause/resume of a single named schedule, the point read of one schedule, and the
/// keyset-paginated schedule list. Reached through <see cref="IJobs.Schedules"/>.
/// </summary>
public interface ISchedules
{
    /// <summary>Point-read the schedule identified by <paramref name="schedule"/>, in any status, with the members its <see cref="ListSchedulesItem"/> carries; null when the path names no schedule. A malformed name throws <see cref="ArgumentException"/>.</summary>
    Task<GetScheduleResponse?> GetAsync(ScheduleLookup schedule, CancellationToken ct = default);

    /// <summary>Pause the schedule identified by <paramref name="schedule"/>. Null <paramref name="untilUtc"/> pauses indefinitely; a timestamp auto-resumes. Records <paramref name="reasonMessage"/> on the audit event. A missing or orphaned schedule is NotFound; a past untilUtc is Rejected.</summary>
    Task<PauseScheduleResponse> PauseAsync(
        ScheduleLookup schedule,
        DateTimeOffset? untilUtc = null,
        string? reasonMessage = null,
        CancellationToken ct = default
    );

    /// <summary>Resume the schedule identified by <paramref name="schedule"/>: clears the pause and keeps the cursor, so the misfire policy decides the missed window at the next admission pass. A missing or orphaned schedule is NotFound.</summary>
    Task<ResumeScheduleResponse> ResumeAsync(ScheduleLookup schedule, string? reasonMessage = null, CancellationToken ct = default);

    /// <summary>Fires the schedule identified by <paramref name="schedule"/> right now as a manual firing: on a Permanent definition the permanent job is fired when it is Idle, on a PerOccurrence definition a manual root is admitted and charged to the schedule, and no schedule cursor moves. <paramref name="reasonMessage"/> rides the audit event's reason message alongside the schedule name (this verb writes no schedule row, so the reasonMessage is not persisted anywhere else). Missing/orphaned schedule is NotFound; a paused schedule is Rejected (resume first), and so is one in a suspended namespace, a permanent job that is not Idle, or a schedule already at capacity. Applied answers the job it made ready as <see cref="TriggerScheduleResponse.JobRef"/>, the permanent job or the new root, which has not run yet. Calls are not deduplicated: a retry after a lost response admits a second root on a PerOccurrence definition, while a permanent job rejects it until it is Idle again.</summary>
    Task<TriggerScheduleResponse> TriggerAsync(ScheduleLookup schedule, string? reasonMessage = null, CancellationToken ct = default);

    /// <summary>List schedules next-run first, optionally filtered by namespace, name, and liveness.</summary>
    Task<ListSchedulesResponse> ListAsync(ListSchedulesQuery? query = null, CancellationToken ct = default);

    /// <summary>
    /// Previews up to <paramref name="count"/> (clamped to [1, 50]) upcoming fire instants of the schedule, computed live
    /// from the current clock with its expression, time zone, bounds and availability calendar: an occurrence outside
    /// every window is left out. No persisted cursor is used or advanced. A paused schedule still previews: pause
    /// decides whether it fires, not what the expression says. Returns fewer entries, down to none, when the expression
    /// is exhausted; a missing schedule is null.
    /// </summary>
    Task<PreviewScheduleResponse?> PreviewAsync(ScheduleLookup schedule, int count = 10, CancellationToken ct = default);

    /// <summary>
    /// <see cref="PreviewAsync"/> with the occurrences strictly after
    /// <paramref name="fromUtc"/> in place of the current clock. An interval keeps its own grid. An instant in the past
    /// answers what the schedule as it is stored now would have fired, which is no record of what did. A class of the
    /// application's own that implements this interface and does not forward the call throws
    /// <see cref="NotSupportedException"/> here.
    /// </summary>
    Task<PreviewScheduleResponse?> PreviewFromAsync(
        ScheduleLookup schedule,
        DateTimeOffset fromUtc,
        int count = 10,
        CancellationToken ct = default
    ) =>
        throw new NotSupportedException(
            $"{GetType().Name} does not implement ISchedules.PreviewFromAsync: pass the call to the ISchedules it wraps, or answer it itself."
        );

    /// <summary>
    /// Creates or updates a runtime dynamic recurring schedule addressed by <paramref name="schedule"/>. Code-declared
    /// schedules are rejected; updates preserve an active pause and retime the cursor when the timing fingerprint changes.
    /// </summary>
    Task<UpsertScheduleResponse> UpsertAsync(ScheduleLookup schedule, UpsertScheduleRequest request, CancellationToken ct = default);

    /// <summary>
    /// Creates or updates a runtime dynamic recurring schedule for the job handling <typeparamref name="TInput"/> using a
    /// cron or interval <paramref name="expression"/>, serializing <paramref name="input"/> through the registered serializer.
    /// </summary>
    Task<UpsertScheduleResponse> UpsertAsync<TInput>(
        string scheduleName,
        TInput input,
        string expression,
        Action<DynamicScheduleOptions>? configure = null,
        CancellationToken ct = default
    )
        where TInput : notnull;

    /// <summary>
    /// Creates or updates a runtime dynamic recurring schedule for the job handling <typeparamref name="TInput"/> driven by
    /// the published occurrence calendar <paramref name="calendarName"/>, serializing <paramref name="input"/>.
    /// </summary>
    Task<UpsertScheduleResponse> UpsertCalendarAsync<TInput>(
        string scheduleName,
        TInput input,
        string calendarName,
        Action<DynamicScheduleOptions>? configure = null,
        CancellationToken ct = default
    )
        where TInput : notnull;

    /// <summary>
    /// Hard-deletes a runtime dynamic recurring schedule addressed by <paramref name="schedule"/> and records
    /// <c>schedule.removed</c>. Code-declared schedules are rejected; already-admitted jobs finish independently and do
    /// not count toward <c>MaxOutstanding</c> if a new schedule is later created with the same name.
    /// </summary>
    Task<RemoveScheduleResponse> RemoveAsync(ScheduleLookup schedule, string? reasonMessage = null, CancellationToken ct = default);

    /// <summary>
    /// Hard-deletes the runtime dynamic recurring schedule named <paramref name="scheduleName"/> on the job handling
    /// <typeparamref name="TInput"/>; already-admitted jobs finish independently and do not count toward a recreated
    /// schedule's <c>MaxOutstanding</c>.
    /// </summary>
    Task<RemoveScheduleResponse> RemoveAsync<TInput>(string scheduleName, string? reasonMessage = null, CancellationToken ct = default)
        where TInput : notnull;
}
