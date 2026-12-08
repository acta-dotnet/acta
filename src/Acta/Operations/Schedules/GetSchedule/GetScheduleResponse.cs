using System.Text.Json.Serialization;

namespace Acta;

/// <summary>
/// One schedule: what it fires and when, how it behaves when occurrences pile up or go stale, and where the engine stands with it. A
/// schedule is addressed by its namespace, job name, and schedule name.
/// </summary>
public sealed class GetScheduleResponse
{
    /// <summary>The schedule's internal id; the JSON omits it.</summary>
    [JsonIgnore]
    public int ScheduleId { get; init; }

    /// <summary>The internal id of the permanent job the schedule fires; the JSON omits it and carries jobRef.</summary>
    [JsonIgnore]
    public long? JobId { get; init; }

    /// <summary>The internal id of the schedule's definition; the JSON omits it.</summary>
    [JsonIgnore]
    public int DefinitionId { get; init; }

    /// <summary>The namespace of the schedule's definition.</summary>
    public string JobNamespace { get; init; }

    /// <summary>The name of the schedule's definition.</summary>
    public string JobName { get; init; }

    /// <summary>The schedule's name within its definition.</summary>
    public string ScheduleName { get; init; }

    /// <summary>Whether expression is a cron expression, an interval, or a calendar's name.</summary>
    public ScheduleExpressionKindCode ExpressionKind { get; init; }

    /// <summary>The cron expression, the interval such as 5m or PT5M, or the calendar's name.</summary>
    public string Expression { get; init; }

    /// <summary>The IANA time zone the schedule's expression is evaluated in.</summary>
    public string TimeZoneId { get; init; }

    /// <summary>What the schedule does about occurrences it missed during downtime.</summary>
    public MisfireStrategyCode MisfireStrategy { get; init; }

    /// <summary>The schedule's next occurrence, in UTC; null when it has none.</summary>
    public DateTime? NextOccurrenceAtUtc { get; init; }

    /// <summary>When the engine next looks at the schedule, in UTC; null while nothing timed ends its wait.</summary>
    public DateTime? NextEvaluationAtUtc { get; init; }

    /// <summary>Why the next evaluation is when it is.</summary>
    public ScheduleEvaluationStatusCode EvaluationStatus { get; init; }

    /// <summary>The schedule's status.</summary>
    public ScheduleStatusCode Status { get; init; }

    /// <summary>When the schedule's pause ends, in UTC; null when it is not paused or is paused until resumed.</summary>
    public DateTime? PausedUntilUtc { get; init; }

    /// <summary>When the row was created, in UTC.</summary>
    public DateTime CreatedAtUtc { get; init; }

    /// <summary>When the row last changed, in UTC.</summary>
    public DateTime ModifiedAtUtc { get; init; }

    /// <summary>The schedule's version, which every change to it increments.</summary>
    public long Version { get; init; }

    /// <summary>The ref of the permanent job the schedule fires; null for a schedule that enqueues a new job for each occurrence. A permanent schedule's events are its permanent job's, read at GET /jobs/{jobRef}/events with this ref; GET /definitions/{jobNamespace}/{jobName}/events lists every schedule's events, a per-occurrence schedule's included. Each names its schedule in detailsText.</summary>
    public JobRef? JobRef { get; init; }

    /// <summary>How many admitted occurrences may be unsettled at once.</summary>
    public int MaxOutstanding { get; init; }

    /// <summary>How many admitted occurrences are unsettled now.</summary>
    public int OutstandingCount { get; init; }

    /// <summary>What a due occurrence does while the schedule is at maxOutstanding: wait or skip.</summary>
    public ScheduleFullBehaviorCode FullBehavior { get; init; }

    /// <summary>How the schedule delivers work: by firing the definition's permanent job, or by enqueueing a new job for each occurrence.</summary>
    public ScheduledDeliveryCode ScheduledDelivery { get; init; }

    /// <summary>How old an occurrence may get before it expires unadmitted, in seconds; null means it never expires.</summary>
    public int? ExpireAfterSeconds { get; init; }

    /// <summary>What follows an expired occurrence, skipped either way: the schedule continues or pauses. Null when occurrences never expire.</summary>
    public ScheduleExpireActionCode? ExpireAction { get; init; }

    /// <summary>The availability calendar the schedule observes; null when it observes none.</summary>
    public string? AvailabilityCalendarName { get; init; }

    /// <summary>The first instant an occurrence may fall on, in UTC; null for no lower bound.</summary>
    public DateTime? StartAtUtc { get; init; }

    /// <summary>The instant from which no occurrence falls, in UTC; null for no upper bound. The bound is on the occurrence's own time, not on when it runs.</summary>
    public DateTime? EndBeforeUtc { get; init; }

    /// <summary>Who owns the schedule: declared in application code or dynamic at runtime.</summary>
    public ScheduleOriginCode Origin { get; init; }

    /// <summary>The tenant assigned to each occurrence admitted by a dynamic PerOccurrence schedule; null when tenant-less.</summary>
    public string? TenantName { get; init; }

    /// <summary>The payload format name of a per-schedule input override (none, json, bytes, or custom-N); null when inheriting the definition default.</summary>
    public string? InputFormat { get; init; }

    /// <summary>The UTF-8 JSON text of a per-schedule input override when inputFormat is json; null otherwise.</summary>
    public string? InputText { get; init; }

    public GetScheduleResponse(
        int ScheduleId,
        long? JobId,
        int DefinitionId,
        string JobNamespace,
        string JobName,
        string ScheduleName,
        ScheduleExpressionKindCode ExpressionKind,
        string Expression,
        string TimeZoneId,
        MisfireStrategyCode MisfireStrategy,
        DateTime? NextOccurrenceAtUtc,
        DateTime? NextEvaluationAtUtc,
        ScheduleEvaluationStatusCode EvaluationStatus,
        ScheduleStatusCode Status,
        DateTime? PausedUntilUtc,
        DateTime CreatedAtUtc,
        DateTime ModifiedAtUtc,
        long Version,
        JobRef? JobRef,
        int MaxOutstanding,
        int OutstandingCount,
        ScheduleFullBehaviorCode FullBehavior,
        ScheduledDeliveryCode ScheduledDelivery,
        int? ExpireAfterSeconds,
        ScheduleExpireActionCode? ExpireAction,
        string? AvailabilityCalendarName,
        DateTime? StartAtUtc,
        DateTime? EndBeforeUtc,
        ScheduleOriginCode Origin = ScheduleOriginCode.Declared,
        string? TenantName = null,
        string? InputFormat = null,
        string? InputText = null
    )
    {
        this.ScheduleId = ScheduleId;
        this.JobId = JobId;
        this.DefinitionId = DefinitionId;
        this.JobNamespace = JobNamespace;
        this.JobName = JobName;
        this.ScheduleName = ScheduleName;
        this.ExpressionKind = ExpressionKind;
        this.Expression = Expression;
        this.TimeZoneId = TimeZoneId;
        this.MisfireStrategy = MisfireStrategy;
        this.NextOccurrenceAtUtc = NextOccurrenceAtUtc;
        this.NextEvaluationAtUtc = NextEvaluationAtUtc;
        this.EvaluationStatus = EvaluationStatus;
        this.Status = Status;
        this.PausedUntilUtc = PausedUntilUtc;
        this.CreatedAtUtc = CreatedAtUtc;
        this.ModifiedAtUtc = ModifiedAtUtc;
        this.Version = Version;
        this.JobRef = JobRef;
        this.MaxOutstanding = MaxOutstanding;
        this.OutstandingCount = OutstandingCount;
        this.FullBehavior = FullBehavior;
        this.ScheduledDelivery = ScheduledDelivery;
        this.ExpireAfterSeconds = ExpireAfterSeconds;
        this.ExpireAction = ExpireAction;
        this.AvailabilityCalendarName = AvailabilityCalendarName;
        this.StartAtUtc = StartAtUtc;
        this.EndBeforeUtc = EndBeforeUtc;
        this.Origin = Origin;
        this.TenantName = TenantName;
        this.InputFormat = InputFormat;
        this.InputText = InputText;
    }
}
