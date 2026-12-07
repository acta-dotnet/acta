namespace Acta;

/// <summary>
/// Parsed options for <c>jobs schedule &lt;list|get|upsert|remove&gt;</c> subcommands.
/// </summary>
internal sealed record CliScheduleOptions(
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
    string? TenantName = null,
    string? InputJson = null,
    string? Description = null,
    string? JobName = null,
    ScheduleOriginCode? Origin = null,
    bool All = false
);
