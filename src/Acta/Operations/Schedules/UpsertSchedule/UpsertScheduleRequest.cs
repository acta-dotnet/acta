namespace Acta;

/// <summary>
/// Configuration for creating or updating a runtime dynamic recurring schedule via
/// <see cref="ISchedules.UpsertAsync(ScheduleLookup, UpsertScheduleRequest, CancellationToken)"/>.
/// Specify exactly one of <see cref="Expression"/> (5/6-field cron or interval) or <see cref="Calendar"/>.
/// <see cref="TenantName"/> and <see cref="Input"/> apply to <see cref="ScheduledDeliveryCode.PerOccurrence"/>
/// definitions only; omitting <see cref="Input"/> inherits the definition's default input.
/// </summary>
public sealed record UpsertScheduleRequest(
    string? Expression = null,
    string? Calendar = null,
    string? TimeZoneId = null,
    MisfireStrategyCode MisfireStrategy = MisfireStrategyCode.Skip,
    int MaxOutstanding = 1,
    ScheduleFullBehaviorCode FullBehavior = ScheduleFullBehaviorCode.Wait,
    TimeSpan? ExpireAfter = null,
    ScheduleExpireActionCode? ExpireAction = null,
    string? Availability = null,
    DateTimeOffset? StartAtUtc = null,
    DateTimeOffset? EndBeforeUtc = null,
    string? Description = null,
    string? TenantName = null,
    JobPayload? Input = null,
    string? ReasonMessage = null
);
