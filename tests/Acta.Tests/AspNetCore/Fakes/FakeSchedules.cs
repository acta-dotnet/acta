namespace Acta.Tests.AspNetCore.Fakes;

/// <summary>
/// <see cref="ISchedules"/> staged by schedule name: "missing" reads as absent and "rejected" as a transition the
/// schedule's state forbids; every other name reads as, and applies to, an active schedule at version 2 whose next
/// occurrence is <see cref="NextOccurrence"/>, leaving it at version 3.
/// </summary>
internal sealed class FakeSchedules : ActingFake<FakeSchedules>, ISchedules
{
    private static readonly DateTime NextOccurrence = new(2026, 6, 12, 10, 0, 0, DateTimeKind.Utc);

    /// <summary>The permanent slot every found schedule fires.</summary>
    public static readonly JobRef SlotJobRef = new(Guid.Parse("00000000-0000-0000-0000-000000000045"));

    public FakeSchedules()
    {
        Get = static (schedule, _) => Task.FromResult(schedule.ScheduleName == "missing" ? null : Found(schedule));
        Pause = static (schedule, untilUtc, _, _, _) =>
            Task.FromResult(
                Staged(schedule, static (action, status) => new PauseScheduleResponse(action, status, null, null, null))
                    ?? new PauseScheduleResponse(ControlAction.Applied, ScheduleStatusCode.Paused, untilUtc, NextOccurrence, 3)
            );
        Resume = static (schedule, _, _, _) =>
            Task.FromResult(
                Staged(schedule, static (action, status) => new ResumeScheduleResponse(action, status, null, null, null))
                    ?? new ResumeScheduleResponse(ControlAction.Applied, ScheduleStatusCode.Active, null, NextOccurrence, 3)
            );
        Trigger = (schedule, reason, actor, _) => Task.FromResult(Triggered(schedule, reason, actor));
        List = static (_, _) => Task.FromResult(new ListSchedulesResponse([], null, false, 50, null));
        Preview = static (schedule, _, _) =>
            Task.FromResult<PreviewScheduleResponse?>(
                schedule.ScheduleName == "missing"
                    ? null
                    : new PreviewScheduleResponse("0 9 * * *", "UTC", [new DateTime(2026, 6, 12, 9, 0, 0, DateTimeKind.Utc)])
            );
        Upsert = (schedule, _, _, _) => Task.FromResult(Upserted(schedule));
        Remove = static (schedule, _, _, _) =>
            Task.FromResult(
                schedule.ScheduleName switch
                {
                    "missing" => new RemoveScheduleResponse(ControlAction.NotFound, null),
                    "rejected" => new RemoveScheduleResponse(
                        ControlAction.Rejected,
                        2,
                        "Schedule is declared in code and cannot be removed at runtime."
                    ),
                    _ => new RemoveScheduleResponse(ControlAction.Applied, 2),
                }
            );
    }

    private readonly HashSet<string> _created = new(StringComparer.Ordinal);

    private UpsertScheduleResponse Upserted(ScheduleLookup schedule)
    {
        if (schedule.ScheduleName == "missing")
        {
            return new UpsertScheduleResponse(ControlAction.NotFound, false, null, null, null, null);
        }

        if (schedule.ScheduleName == "rejected")
        {
            return new UpsertScheduleResponse(
                ControlAction.Rejected,
                false,
                null,
                null,
                null,
                null,
                "Schedule is declared in code and cannot be modified at runtime."
            );
        }

        var key = $"{schedule.JobNamespace}/{schedule.JobName}/{schedule.ScheduleName}";
        var created = _created.Add(key);
        return new UpsertScheduleResponse(ControlAction.Applied, created, ScheduleStatusCode.Active, null, NextOccurrence, created ? 1 : 2);
    }

    /// <summary>Applied triggers; a staged outcome records nothing.</summary>
    public List<(string ScheduleName, string? Note, string? Actor)> TriggerCalls { get; } = [];

    public Func<ScheduleLookup, CancellationToken, Task<GetScheduleResponse?>> Get { get; set; }

    public Func<ScheduleLookup, DateTime?, string?, string?, CancellationToken, Task<PauseScheduleResponse>> Pause { get; set; }

    public Func<ScheduleLookup, string?, string?, CancellationToken, Task<ResumeScheduleResponse>> Resume { get; set; }

    public Func<ScheduleLookup, string?, string?, CancellationToken, Task<TriggerScheduleResponse>> Trigger { get; set; }

    public Func<ListSchedulesQuery, CancellationToken, Task<ListSchedulesResponse>> List { get; set; }

    public Func<ScheduleLookup, int, CancellationToken, Task<PreviewScheduleResponse?>> Preview { get; set; }

    public Func<ScheduleLookup, UpsertScheduleRequest, string?, CancellationToken, Task<UpsertScheduleResponse>> Upsert { get; set; }

    public Func<ScheduleLookup, string?, string?, CancellationToken, Task<RemoveScheduleResponse>> Remove { get; set; }

    Task<GetScheduleResponse?> ISchedules.GetAsync(ScheduleLookup schedule, CancellationToken ct) => Get(schedule, ct);

    Task<PauseScheduleResponse> ISchedules.PauseAsync(
        ScheduleLookup schedule,
        DateTimeOffset? untilUtc,
        string? reasonMessage,
        CancellationToken ct
    ) => Pause(schedule, untilUtc?.UtcDateTime, reasonMessage, Actor, ct);

    Task<ResumeScheduleResponse> ISchedules.ResumeAsync(ScheduleLookup schedule, string? reasonMessage, CancellationToken ct) =>
        Resume(schedule, reasonMessage, Actor, ct);

    Task<TriggerScheduleResponse> ISchedules.TriggerAsync(ScheduleLookup schedule, string? reasonMessage, CancellationToken ct) =>
        Trigger(schedule, reasonMessage, Actor, ct);

    Task<ListSchedulesResponse> ISchedules.ListAsync(ListSchedulesQuery query, CancellationToken ct) => List(query, ct);

    Task<PreviewScheduleResponse?> ISchedules.PreviewAsync(ScheduleLookup schedule, int count, CancellationToken ct) =>
        Preview(schedule, count, ct);

    Task<UpsertScheduleResponse> ISchedules.UpsertAsync(ScheduleLookup schedule, UpsertScheduleRequest request, CancellationToken ct) =>
        Upsert(schedule, request, Actor, ct);

    Task<UpsertScheduleResponse> ISchedules.UpsertAsync<TInput>(
        string scheduleName,
        TInput input,
        string expression,
        Action<DynamicScheduleOptions>? configure,
        CancellationToken ct
    ) =>
        Upsert(
            new ScheduleLookup("default", typeof(TInput).Name, scheduleName),
            new UpsertScheduleRequest(Expression: expression),
            Actor,
            ct
        );

    Task<UpsertScheduleResponse> ISchedules.UpsertCalendarAsync<TInput>(
        string scheduleName,
        TInput input,
        string calendarName,
        Action<DynamicScheduleOptions>? configure,
        CancellationToken ct
    ) =>
        Upsert(
            new ScheduleLookup("default", typeof(TInput).Name, scheduleName),
            new UpsertScheduleRequest(Calendar: calendarName),
            Actor,
            ct
        );

    Task<RemoveScheduleResponse> ISchedules.RemoveAsync(ScheduleLookup schedule, string? reasonMessage, CancellationToken ct) =>
        Remove(schedule, reasonMessage, Actor, ct);

    Task<RemoveScheduleResponse> ISchedules.RemoveAsync<TInput>(string scheduleName, string? reasonMessage, CancellationToken ct) =>
        Remove(new ScheduleLookup("default", typeof(TInput).Name, scheduleName), reasonMessage, Actor, ct);

    /// <summary>The schedule a found path names: a daily cron on its definition's permanent slot, job 45.</summary>
    private static GetScheduleResponse Found(ScheduleLookup schedule) =>
        new(
            ScheduleId: 3,
            JobId: 45,
            DefinitionId: 5,
            JobNamespace: schedule.JobNamespace,
            JobName: schedule.JobName,
            ScheduleName: schedule.ScheduleName,
            ExpressionKind: ScheduleExpressionKindCode.Cron,
            Expression: "0 9 * * *",
            TimeZoneId: "UTC",
            MisfireStrategy: MisfireStrategyCode.Skip,
            NextOccurrenceAtUtc: NextOccurrence,
            NextEvaluationAtUtc: NextOccurrence,
            EvaluationStatus: ScheduleEvaluationStatusCode.Scheduled,
            Status: ScheduleStatusCode.Active,
            PausedUntilUtc: null,
            CreatedAtUtc: NextOccurrence.AddDays(-1),
            ModifiedAtUtc: NextOccurrence.AddDays(-1),
            Version: 2,
            JobRef: SlotJobRef,
            MaxOutstanding: 1,
            OutstandingCount: 0,
            FullBehavior: ScheduleFullBehaviorCode.Wait,
            ScheduledDelivery: ScheduledDeliveryCode.Permanent,
            ExpireAfterSeconds: null,
            ExpireAction: null,
            AvailabilityCalendarName: null,
            StartAtUtc: null,
            EndBeforeUtc: null
        );

    /// <summary>The two staged outcomes every schedule verb shares; null means the verb applies, so each verb keeps its
    /// own applied shape.</summary>
    private static T? Staged<T>(ScheduleLookup schedule, Func<ControlAction, ScheduleStatusCode?, T> response)
        where T : class =>
        schedule.ScheduleName switch
        {
            "missing" => response(ControlAction.NotFound, null),
            "rejected" => response(ControlAction.Rejected, ScheduleStatusCode.Paused),
            "unchanged" => response(ControlAction.AlreadyInState, ScheduleStatusCode.Paused),
            _ => null,
        };

    private TriggerScheduleResponse Triggered(ScheduleLookup schedule, string? reasonMessage, string? actor)
    {
        if (Staged(schedule, static (action, status) => new TriggerScheduleResponse(action, status, null, null, null, null)) is { } staged)
        {
            return staged;
        }

        TriggerCalls.Add((schedule.ScheduleName, reasonMessage, actor));
        return new TriggerScheduleResponse(ControlAction.Applied, ScheduleStatusCode.Active, null, NextOccurrence, 3, SlotJobRef);
    }
}
