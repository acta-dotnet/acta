namespace Acta;

/// <summary>
/// Parsed options for <c>jobs schedule &lt;list|get|upsert|remove|trigger|preview&gt;</c> subcommands.
/// </summary>
internal sealed class CliScheduleOptions
{
    public readonly string? Expression;
    public readonly string? Calendar;
    public readonly string? TimeZoneId;
    public readonly MisfireStrategy MisfireStrategy;
    public readonly int MaxOutstanding;
    public readonly ScheduleFullBehavior FullBehavior;
    public readonly TimeSpan? ExpireAfter;
    public readonly ScheduleExpireAction? ExpireAction;
    public readonly string? Availability;
    public readonly DateTimeOffset? StartAtUtc;
    public readonly DateTimeOffset? EndBeforeUtc;
    public readonly string? TenantName;
    public readonly string? InputJson;
    public readonly string? Description;
    public readonly string? JobName;
    public readonly ScheduleOrigin? Origin;
    public readonly bool All;
    public readonly DateTimeOffset? FromUtc;
    public readonly int Count;

    public CliScheduleOptions(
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
        string? TenantName = null,
        string? InputJson = null,
        string? Description = null,
        string? JobName = null,
        ScheduleOrigin? Origin = null,
        bool All = false,
        DateTimeOffset? FromUtc = null,
        int Count = 10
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
        this.FromUtc = FromUtc;
        this.Count = Count;
    }
}
