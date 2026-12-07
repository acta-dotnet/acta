namespace Acta.AspNetCore;

/// <summary>
/// Body of the dynamic schedule upsert: cron or interval expression or published calendar name, timing and capacity
/// options, optional per-schedule tenant and input for PerOccurrence definitions, and an operator reason.
/// </summary>
/// <param name="Expression">A 5- or 6-field cron expression or an interval (e.g. "5m", "PT5M"). Send this or calendar, not both.</param>
/// <param name="Calendar">The name of a published occurrence calendar in this namespace or sys. Send this or expression, not both.</param>
/// <param name="TimeZoneId">IANA or Windows time-zone id; omitted or blank defaults to UTC.</param>
/// <param name="MisfireStrategy">How missed occurrences after downtime or a pause are handled; omitted defaults to skip.</param>
/// <param name="MaxOutstanding">Maximum unsettled root jobs this schedule may hold at once; omitted defaults to 1.</param>
/// <param name="FullBehavior">What admission does when maxOutstanding is reached; omitted defaults to wait.</param>
/// <param name="ExpireAfterSeconds">Optional positive age in seconds past a nominal occurrence before admission drops it; requires expireAction.</param>
/// <param name="ExpireAction">What follows an expired occurrence: continue or pause. Required when expireAfterSeconds is set.</param>
/// <param name="Availability">Optional name of a published availability calendar gating when occurrences may fire.</param>
/// <param name="StartAtUtc">Optional inclusive UTC lower bound on occurrences, at millisecond precision.</param>
/// <param name="EndBeforeUtc">Optional exclusive UTC upper bound on occurrences, at millisecond precision.</param>
/// <param name="Description">Optional human-readable explanation stored on the schedule row (max 512 characters).</param>
/// <param name="TenantName">Optional tenant name for PerOccurrence definitions; omitted leaves the schedule tenant-less.</param>
/// <param name="Input">Optional per-schedule input payload envelope for PerOccurrence definitions; omitted inherits the definition's default input.</param>
/// <param name="ReasonMessage">Why the operator made this call, recorded on the schedule.upserted event.</param>
internal sealed record UpsertScheduleRequest(
    string? Expression = null,
    string? Calendar = null,
    string? TimeZoneId = null,
    MisfireStrategyCode? MisfireStrategy = null,
    int? MaxOutstanding = null,
    ScheduleFullBehaviorCode? FullBehavior = null,
    int? ExpireAfterSeconds = null,
    ScheduleExpireActionCode? ExpireAction = null,
    string? Availability = null,
    DateTime? StartAtUtc = null,
    DateTime? EndBeforeUtc = null,
    string? Description = null,
    string? TenantName = null,
    JobPayloadBody? Input = null,
    string? ReasonMessage = null
) : IControlRequest;
