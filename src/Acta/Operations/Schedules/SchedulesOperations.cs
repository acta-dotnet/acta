using System.Data.Common;

namespace Acta;

/// <summary>The Schedules operations: <see cref="ISchedules"/> for applications, plus the engine's calls.</summary>
internal sealed class SchedulesOperations(
    GetScheduleHandler getSchedule,
    PauseScheduleHandler pauseSchedule,
    ResumeScheduleHandler resumeSchedule,
    TriggerScheduleHandler triggerSchedule,
    ListSchedulesHandler listSchedules,
    PreviewScheduleHandler previewSchedule,
    GetScheduleTargetHandler getScheduleTarget,
    RegisterSchedulesHandler registerSchedules,
    ListScheduleStatesHandler listScheduleStates,
    ListDueSchedulesHandler listDueSchedules,
    GetScheduleHorizonHandler getScheduleHorizon,
    AdmitScheduleFiringsHandler admitScheduleFirings,
    UpsertScheduleHandler upsertSchedule,
    RemoveScheduleHandler removeSchedule,
    JobRequestRouting routing
) : ActorOperations<SchedulesOperations>, ISchedules
{
    public Task<GetScheduleResponse?> GetAsync(ScheduleLookup schedule, CancellationToken ct = default) =>
        getSchedule.HandleAsync(new GetScheduleQuery(schedule), ct);

    public Task<PauseScheduleResponse> PauseAsync(
        ScheduleLookup schedule,
        DateTimeOffset? untilUtc = null,
        string? reasonMessage = null,
        CancellationToken ct = default
    ) => pauseSchedule.HandleAsync(new PauseScheduleCommand(schedule, untilUtc?.UtcDateTime, reasonMessage, Actor), ct);

    public Task<ResumeScheduleResponse> ResumeAsync(
        ScheduleLookup schedule,
        string? reasonMessage = null,
        CancellationToken ct = default
    ) => resumeSchedule.HandleAsync(new ResumeScheduleCommand(schedule, reasonMessage, Actor), ct);

    public Task<TriggerScheduleResponse> TriggerAsync(
        ScheduleLookup schedule,
        string? reasonMessage = null,
        CancellationToken ct = default
    ) => triggerSchedule.HandleAsync(new TriggerScheduleCommand(schedule, reasonMessage, Actor), ct);

    public Task<ListSchedulesResponse> ListAsync(ListSchedulesQuery? query = null, CancellationToken ct = default) =>
        listSchedules.HandleAsync(query ?? new ListSchedulesQuery(), ct);

    public Task<PreviewScheduleResponse?> PreviewAsync(ScheduleLookup schedule, int count = 10, CancellationToken ct = default) =>
        previewSchedule.HandleAsync(new PreviewScheduleQuery(schedule, FromUtc: null, count), ct);

    public Task<PreviewScheduleResponse?> PreviewFromAsync(
        ScheduleLookup schedule,
        DateTimeOffset fromUtc,
        int count = 10,
        CancellationToken ct = default
    ) => previewSchedule.HandleAsync(new PreviewScheduleQuery(schedule, fromUtc.UtcDateTime, count), ct);

    public Task<UpsertScheduleResponse> UpsertAsync(
        ScheduleLookup schedule,
        UpsertScheduleRequest request,
        CancellationToken ct = default
    ) => upsertSchedule.HandleAsync(new UpsertScheduleCommand(schedule, request, Actor), ct);

    public Task<UpsertScheduleResponse> UpsertAsync<TInput>(
        string scheduleName,
        TInput input,
        string expression,
        Action<DynamicScheduleOptions>? configure = null,
        CancellationToken ct = default
    )
        where TInput : notnull => UpsertTypedAsync(scheduleName, input, expression, calendarName: null, configure, ct);

    public Task<UpsertScheduleResponse> UpsertCalendarAsync<TInput>(
        string scheduleName,
        TInput input,
        string calendarName,
        Action<DynamicScheduleOptions>? configure = null,
        CancellationToken ct = default
    )
        where TInput : notnull => UpsertTypedAsync(scheduleName, input, expression: null, calendarName, configure, ct);

    public Task<RemoveScheduleResponse> RemoveAsync(
        ScheduleLookup schedule,
        string? reasonMessage = null,
        CancellationToken ct = default
    ) => removeSchedule.HandleAsync(new RemoveScheduleCommand(schedule, reasonMessage, Actor), ct);

    public Task<RemoveScheduleResponse> RemoveAsync<TInput>(
        string scheduleName,
        string? reasonMessage = null,
        CancellationToken ct = default
    )
        where TInput : notnull
    {
        var (jobNamespace, jobName) = routing.ResolveScheduleRoute<TInput>();
        return RemoveAsync(new ScheduleLookup(jobNamespace, jobName, scheduleName), reasonMessage, ct);
    }

    private Task<UpsertScheduleResponse> UpsertTypedAsync<TInput>(
        string scheduleName,
        TInput input,
        string? expression,
        string? calendarName,
        Action<DynamicScheduleOptions>? configure,
        CancellationToken ct
    )
        where TInput : notnull
    {
        var options = new DynamicScheduleOptions();
        configure?.Invoke(options);
        var (jobNamespace, jobName, payload) = routing.ResolveScheduleInput(input, options.JobNamespace);
        var request = new UpsertScheduleRequest(
            Expression: expression,
            Calendar: calendarName,
            TimeZoneId: options.TimeZoneId,
            MisfireStrategy: options.MisfireStrategy,
            MaxOutstanding: options.MaxOutstanding,
            FullBehavior: options.FullBehavior,
            ExpireAfter: options.ExpireAfter,
            ExpireAction: options.ExpireAction,
            Availability: options.Availability,
            StartAtUtc: options.StartAtUtc,
            EndBeforeUtc: options.EndBeforeUtc,
            Description: options.Description,
            TenantName: options.TenantName,
            Input: payload.IsNone ? null : payload,
            ReasonMessage: options.ReasonMessage
        );
        return UpsertAsync(new ScheduleLookup(jobNamespace, jobName, scheduleName), request, ct);
    }

    /// <summary>The live schedule a path names, as the verbs resolve it; null when the path names nothing.</summary>
    internal ValueTask<GetScheduleTargetResponse?> GetScheduleTargetAsync(ScheduleLookup schedule, CancellationToken ct) =>
        getScheduleTarget.HandleAsync(new GetScheduleTargetQuery(schedule), ct);

    /// <summary>
    /// Registers every definition's recurring slot job and its schedules in one set-based call, answering each slot.
    /// Every deploy re-registers every slot, so this runs against slots a worker may be executing: it
    /// re-asserts the declaration on an idle slot, overwriting an operator reprioritize, and leaves an Executing,
    /// held, or finished slot as it stands.
    /// </summary>
    internal Task<RegisterSchedulesResponse> RegisterSchedulesAsync(RegisterSchedulesCommand command, CancellationToken ct) =>
        registerSchedules.HandleAsync(command, ct);

    /// <summary>
    /// The namespace's persisted (non-orphaned) per-schedule cursors. Drives startup misfire-aware reconciliation and the
    /// slot-pause decision for definitions that dropped every schedule.
    /// </summary>
    internal Task<ListScheduleStatesResponse> ListScheduleStatesAsync(int namespaceId, CancellationToken ct) =>
        listScheduleStates.HandleAsync(new ListScheduleStatesQuery(namespaceId), ct);

    /// <summary>The same read inside <paramref name="transaction"/>, when one is given, so it sees what that transaction wrote.</summary>
    internal Task<ListScheduleStatesResponse> ListScheduleStatesAsync(int namespaceId, DbTransaction? transaction, CancellationToken ct) =>
        listScheduleStates.HandleAsync(new ListScheduleStatesQuery(namespaceId, transaction), ct);

    /// <summary>Every member of each slot with a schedule due for evaluation; the admitter's read.</summary>
    internal Task<ListDueSchedulesResponse> ListDueSchedulesAsync(int namespaceId, DateTime nowUtc, int take, CancellationToken ct) =>
        listDueSchedules.HandleAsync(new ListDueSchedulesQuery(namespaceId, nowUtc, take), ct);

    /// <summary>The namespace's earliest next evaluation, or null, and the database's clock; how long the admitter may sleep.</summary>
    internal Task<GetScheduleHorizonResponse> GetScheduleHorizonAsync(int namespaceId, CancellationToken ct) =>
        getScheduleHorizon.HandleAsync(new GetScheduleHorizonQuery(namespaceId), ct);

    /// <summary>Applies an admission plan atomically; a stale group answers unapplied and the admitter replans it.</summary>
    internal Task<AdmitScheduleFiringsResponse> AdmitScheduleFiringsAsync(AdmitScheduleFiringsCommand command, CancellationToken ct) =>
        admitScheduleFirings.HandleAsync(command, ct);
}
