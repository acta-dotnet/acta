namespace Acta;

/// <summary>
/// Options callback target for typed dynamic schedule overloads on <see cref="ISchedules"/>.
/// Defaults match <see cref="UpsertScheduleRequest"/> and <see cref="ScheduleAttribute"/>.
/// </summary>
public sealed class DynamicScheduleOptions
{
    /// <summary>Optional target namespace override when an input type is registered in more than one namespace.</summary>
    public string? JobNamespace { get; set; }

    /// <summary>IANA time-zone id (e.g. "Europe/Ljubljana") or "UTC"; null or blank defaults to UTC.</summary>
    public string? TimeZoneId { get; set; }

    /// <summary>How missed occurrences are handled after downtime or capacity waits.</summary>
    public MisfireStrategy MisfireStrategy { get; set; } = MisfireStrategy.CatchUpOnce;

    /// <summary>Maximum concurrent unsettled occurrences; must be 1 for Permanent definitions.</summary>
    public int MaxOutstanding { get; set; } = 1;

    /// <summary>Whether due occurrences wait or skip while at <see cref="MaxOutstanding"/>.</summary>
    public ScheduleFullBehavior FullBehavior { get; set; } = ScheduleFullBehavior.Wait;

    /// <summary>Optional positive whole-second age after which unadmitted occurrences expire; paired with <see cref="ExpireAction"/>.</summary>
    public TimeSpan? ExpireAfter { get; set; }

    /// <summary>Whether expiration continues or pauses the schedule; required iff <see cref="ExpireAfter"/> is set.</summary>
    public ScheduleExpireAction? ExpireAction { get; set; }

    /// <summary>Optional availability calendar name (dotted kebab-case) restricting open fire windows.</summary>
    public string? Availability { get; set; }

    /// <summary>Optional inclusive UTC lower bound (millisecond precision).</summary>
    public DateTimeOffset? StartAtUtc { get; set; }

    /// <summary>Optional exclusive UTC upper bound (millisecond precision); must be after <see cref="StartAtUtc"/>.</summary>
    public DateTimeOffset? EndBeforeUtc { get; set; }

    /// <summary>Optional human description (at most 512 characters).</summary>
    public string? Description { get; set; }

    /// <summary>Optional tenant name for PerOccurrence schedules; auto-registered active if absent.</summary>
    public string? TenantName { get; set; }

    /// <summary>Optional audit message recorded on the schedule.upserted event.</summary>
    public string? ReasonMessage { get; set; }
}
