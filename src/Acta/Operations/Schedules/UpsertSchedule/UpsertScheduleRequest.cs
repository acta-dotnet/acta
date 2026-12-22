namespace Acta;

/// <summary>
/// Configuration for creating or updating a runtime dynamic recurring schedule via
/// <see cref="ISchedules.UpsertAsync(ScheduleLookup, UpsertScheduleRequest, CancellationToken)"/>.
/// Specify exactly one of <see cref="Expression"/> (5/6-field cron or interval) or <see cref="Calendar"/>.
/// <see cref="TenantName"/> and <see cref="Input"/> apply to <see cref="ScheduledDelivery.PerOccurrence"/>
/// definitions only; omitting <see cref="Input"/> inherits the definition's default input.
/// </summary>
public sealed record UpsertScheduleRequest(
    string? Expression = null,
    string? Calendar = null,
    string? TimeZoneId = null,
    MisfireStrategy MisfireStrategy = MisfireStrategy.CatchUpOnce,
    int MaxOutstanding = 1,
    ScheduleFullBehavior FullBehavior = ScheduleFullBehavior.Wait,
    TimeSpan? ExpireAfter = null,
    ScheduleExpireAction? ExpireAction = null,
    string? Availability = null,
    DateTimeOffset? StartAtUtc = null,
    DateTimeOffset? EndBeforeUtc = null,
    string? Description = null,
    string? TenantName = null,
    JobPayload? Input = null,
    string? ReasonMessage = null
);
