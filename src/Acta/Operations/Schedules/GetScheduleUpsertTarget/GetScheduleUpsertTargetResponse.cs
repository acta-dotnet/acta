namespace Acta;

/// <summary>
/// Target snapshot read under the namespace exclusive schedule lock before planning and applying a dynamic schedule upsert.
/// </summary>
[DbProjection(ByName = true)]
internal sealed class GetScheduleUpsertTargetResponse
{
    public readonly int NamespaceId;
    public readonly NamespaceStatus NamespaceStatus;
    public readonly int? DefinitionId;
    public readonly DefinitionStatus? DefinitionStatus;
    public readonly ScheduledDelivery? ScheduledDelivery;
    public readonly TenantRequirement? TenantRequirement;
    public readonly byte? DefinitionInputFormatId;
    public readonly byte? DefaultInputFormatId;
    public readonly int? DeadlineSeconds;
    public readonly string? LaneName;
    public readonly int? ScheduleId;
    public readonly ScheduleOrigin? ScheduleOrigin;
    public readonly ScheduleStatus? ScheduleStatus;
    public readonly ScheduleExpressionKind? ExpressionKind;
    public readonly DateTime? IntervalAnchorAtUtc;
    public readonly string? TimingFingerprint;
    public readonly int? MaxOutstanding;
    public readonly ScheduleFullBehavior? FullBehavior;
    public readonly int? ExpireAfterSeconds;
    public readonly ScheduleExpireAction? ExpireAction;
    public readonly DateTime? NextOccurrenceAtUtc;
    public readonly ScheduleEvaluationStatus? EvaluationStatus;
    public readonly TenantStatus? TenantStatus;
    public readonly DateTime NowUtc;

    public GetScheduleUpsertTargetResponse(
        int NamespaceId,
        NamespaceStatus NamespaceStatus,
        int? DefinitionId,
        DefinitionStatus? DefinitionStatus,
        ScheduledDelivery? ScheduledDelivery,
        TenantRequirement? TenantRequirement,
        byte? DefinitionInputFormatId,
        byte? DefaultInputFormatId,
        int? DeadlineSeconds,
        string? LaneName,
        int? ScheduleId,
        ScheduleOrigin? ScheduleOrigin,
        ScheduleStatus? ScheduleStatus,
        ScheduleExpressionKind? ExpressionKind,
        DateTime? IntervalAnchorAtUtc,
        string? TimingFingerprint,
        int? MaxOutstanding,
        ScheduleFullBehavior? FullBehavior,
        int? ExpireAfterSeconds,
        ScheduleExpireAction? ExpireAction,
        DateTime? NextOccurrenceAtUtc,
        ScheduleEvaluationStatus? EvaluationStatus,
        TenantStatus? TenantStatus,
        DateTime NowUtc
    )
    {
        this.NamespaceId = NamespaceId;
        this.NamespaceStatus = NamespaceStatus;
        this.DefinitionId = DefinitionId;
        this.DefinitionStatus = DefinitionStatus;
        this.ScheduledDelivery = ScheduledDelivery;
        this.TenantRequirement = TenantRequirement;
        this.DefinitionInputFormatId = DefinitionInputFormatId;
        this.DefaultInputFormatId = DefaultInputFormatId;
        this.DeadlineSeconds = DeadlineSeconds;
        this.LaneName = LaneName;
        this.ScheduleId = ScheduleId;
        this.ScheduleOrigin = ScheduleOrigin;
        this.ScheduleStatus = ScheduleStatus;
        this.ExpressionKind = ExpressionKind;
        this.IntervalAnchorAtUtc = IntervalAnchorAtUtc;
        this.TimingFingerprint = TimingFingerprint;
        this.MaxOutstanding = MaxOutstanding;
        this.FullBehavior = FullBehavior;
        this.ExpireAfterSeconds = ExpireAfterSeconds;
        this.ExpireAction = ExpireAction;
        this.NextOccurrenceAtUtc = NextOccurrenceAtUtc;
        this.EvaluationStatus = EvaluationStatus;
        this.TenantStatus = TenantStatus;
        this.NowUtc = NowUtc;
    }
}
