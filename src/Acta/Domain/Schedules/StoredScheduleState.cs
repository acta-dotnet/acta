namespace Acta;

/// <summary>
/// What registration reads of a stored schedule at a deploy, keyed downstream by <c>(DefinitionId, ScheduleName)</c>:
/// the cursor, the timing fingerprint and interval anchor it was registered under, and the owning slot's status, the
/// same on every row of one slot and null for a PerOccurrence definition, which has no slot.
/// </summary>
[DbProjection(ByName = true)]
internal sealed class StoredScheduleState
{
    public readonly int DefinitionId;
    public readonly string ScheduleName;
    public readonly DateTime? NextOccurrenceAtUtc;
    public readonly JobStatusCode? SlotStatus;
    public readonly ScheduleExpressionKindCode? ExpressionKind;
    public readonly DateTime? IntervalAnchorAtUtc;
    public readonly string? TimingFingerprint;
    public readonly ScheduleOriginCode Origin;
    public readonly string? Expression;
    public readonly string? TimeZoneId;
    public readonly string? AvailabilityCalendarName;
    public readonly DateTime? StartAtUtc;
    public readonly DateTime? EndBeforeUtc;

    public StoredScheduleState(
        int DefinitionId,
        string ScheduleName,
        DateTime? NextOccurrenceAtUtc,
        JobStatusCode? SlotStatus = null,
        ScheduleExpressionKindCode? ExpressionKind = null,
        DateTime? IntervalAnchorAtUtc = null,
        string? TimingFingerprint = null,
        ScheduleOriginCode Origin = ScheduleOriginCode.Declared,
        string? Expression = null,
        string? TimeZoneId = null,
        string? AvailabilityCalendarName = null,
        DateTime? StartAtUtc = null,
        DateTime? EndBeforeUtc = null
    )
    {
        this.DefinitionId = DefinitionId;
        this.ScheduleName = ScheduleName;
        this.NextOccurrenceAtUtc = NextOccurrenceAtUtc;
        this.SlotStatus = SlotStatus;
        this.ExpressionKind = ExpressionKind;
        this.IntervalAnchorAtUtc = IntervalAnchorAtUtc;
        this.TimingFingerprint = TimingFingerprint;
        this.Origin = Origin;
        this.Expression = Expression;
        this.TimeZoneId = TimeZoneId;
        this.AvailabilityCalendarName = AvailabilityCalendarName;
        this.StartAtUtc = StartAtUtc;
        this.EndBeforeUtc = EndBeforeUtc;
    }
}
