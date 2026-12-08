namespace Acta;

/// <summary>
/// Parsed options for <c>jobs schedule &lt;list|get|upsert|remove&gt;</c> subcommands.
/// </summary>
internal sealed class CliScheduleOptions
{
    public readonly string? Expression;
    public readonly string? Calendar;
    public readonly string? TimeZoneId;
    public readonly MisfireStrategyCode MisfireStrategy;
    public readonly int MaxOutstanding;
    public readonly ScheduleFullBehaviorCode FullBehavior;
    public readonly TimeSpan? ExpireAfter;
    public readonly ScheduleExpireActionCode? ExpireAction;
    public readonly string? Availability;
    public readonly DateTimeOffset? StartAtUtc;
    public readonly DateTimeOffset? EndBeforeUtc;
    public readonly string? TenantName;
    public readonly string? InputJson;
    public readonly string? Description;
    public readonly string? JobName;
    public readonly ScheduleOriginCode? Origin;
    public readonly bool All;

    public CliScheduleOptions(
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
    )
    {
        this.Expression = Expression;
        this.Calendar = Calendar;
        this.TimeZoneId = TimeZoneId;
        this.MisfireStrategy = MisfireStrategy;
        this.MaxOutstanding = MaxOutstanding;
        this.FullBehavior = FullBehavior;
        this.ExpireAfter = ExpireAfter;
        this.ExpireAction = ExpireAction;
        this.Availability = Availability;
        this.StartAtUtc = StartAtUtc;
        this.EndBeforeUtc = EndBeforeUtc;
        this.TenantName = TenantName;
        this.InputJson = InputJson;
        this.Description = Description;
        this.JobName = JobName;
        this.Origin = Origin;
        this.All = All;
    }
}
