namespace Acta.AspNetCore;

/// <summary>
/// Body of the dynamic schedule upsert: cron or interval expression or published calendar name, timing and capacity
/// options, optional per-schedule tenant and input for PerOccurrence definitions, and an operator reason.
/// </summary>
internal sealed class UpsertScheduleRequest : IControlRequest
{
    /// <summary>A 5- or 6-field cron expression or an interval (e.g. "5m", "PT5M"). Send this or calendar, not both.</summary>
    public string? Expression { get; init; }

    /// <summary>The name of a published occurrence calendar in this namespace or sys. Send this or expression, not both.</summary>
    public string? Calendar { get; init; }

    /// <summary>IANA time-zone id (e.g. "Europe/Ljubljana") or "UTC"; omitted or blank defaults to UTC.</summary>
    public string? TimeZoneId { get; init; }

    /// <summary>How missed occurrences after downtime or a pause are handled; omitted defaults to catch-up-once.</summary>
    public MisfireStrategy? MisfireStrategy { get; init; }

    /// <summary>Maximum unsettled root jobs this schedule may hold at once; omitted defaults to 1.</summary>
    public int? MaxOutstanding { get; init; }

    /// <summary>What admission does when maxOutstanding is reached; omitted defaults to wait.</summary>
    public ScheduleFullBehavior? FullBehavior { get; init; }

    /// <summary>Optional positive age in seconds past a nominal occurrence before admission drops it; requires expireAction.</summary>
    public int? ExpireAfterSeconds { get; init; }

    /// <summary>What follows an expired occurrence: continue or pause. Required when expireAfterSeconds is set.</summary>
    public ScheduleExpireAction? ExpireAction { get; init; }

    /// <summary>Optional name of a published availability calendar gating when occurrences may fire.</summary>
    public string? Availability { get; init; }

    /// <summary>Optional inclusive UTC lower bound on occurrences, at millisecond precision.</summary>
    public DateTime? StartAtUtc { get; init; }

    /// <summary>Optional exclusive UTC upper bound on occurrences, at millisecond precision.</summary>
    public DateTime? EndBeforeUtc { get; init; }

    /// <summary>Optional human-readable explanation stored on the schedule row (max 512 characters).</summary>
    public string? Description { get; init; }

    /// <summary>Optional tenant name for PerOccurrence definitions; omitted leaves the schedule tenant-less.</summary>
    public string? TenantName { get; init; }

    /// <summary>Optional per-schedule input payload envelope for PerOccurrence definitions; omitted inherits the definition's default input.</summary>
    public JobPayloadBody? Input { get; init; }

    /// <summary>Why the operator made this call, recorded on the schedule.upserted event.</summary>
    public string? ReasonMessage { get; init; }

    public UpsertScheduleRequest(
        string? Expression = null,
        string? Calendar = null,
        string? TimeZoneId = null,
        MisfireStrategy? MisfireStrategy = null,
        int? MaxOutstanding = null,
        ScheduleFullBehavior? FullBehavior = null,
        int? ExpireAfterSeconds = null,
        ScheduleExpireAction? ExpireAction = null,
        string? Availability = null,
        DateTime? StartAtUtc = null,
        DateTime? EndBeforeUtc = null,
        string? Description = null,
        string? TenantName = null,
        JobPayloadBody? Input = null,
        string? ReasonMessage = null
    )
    {
        this.Expression = Expression;
        this.Calendar = Calendar;
        this.TimeZoneId = TimeZoneId;
        this.MisfireStrategy = MisfireStrategy;
        this.MaxOutstanding = MaxOutstanding;
        this.FullBehavior = FullBehavior;
        this.ExpireAfterSeconds = ExpireAfterSeconds;
        this.ExpireAction = ExpireAction;
        this.Availability = Availability;
        this.StartAtUtc = StartAtUtc;
        this.EndBeforeUtc = EndBeforeUtc;
        this.Description = Description;
        this.TenantName = TenantName;
        this.Input = Input;
        this.ReasonMessage = ReasonMessage;
    }
}
