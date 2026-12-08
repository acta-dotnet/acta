namespace Acta;

/// <summary>
/// Target snapshot read under the namespace exclusive schedule lock before planning and applying a dynamic schedule upsert.
/// </summary>
[DbProjection(ByName = true)]
internal sealed class GetScheduleUpsertTargetResponse
{
    public readonly int NamespaceId;
    public readonly NamespaceStatusCode NamespaceStatus;
    public readonly int? DefinitionId;
    public readonly DefinitionStatusCode? DefinitionStatus;
    public readonly ScheduledDeliveryCode? ScheduledDelivery;
    public readonly TenantRequirementCode? TenantRequirement;
    public readonly byte? DefinitionInputFormatId;
    public readonly byte? DefaultInputFormatId;
    public readonly int? DeadlineSeconds;
    public readonly string? LaneName;
    public readonly int? ScheduleId;
    public readonly ScheduleOriginCode? ScheduleOrigin;
    public readonly ScheduleStatusCode? ScheduleStatus;
    public readonly ScheduleExpressionKindCode? ExpressionKind;
    public readonly DateTime? IntervalAnchorAtUtc;
    public readonly string? TimingFingerprint;
    public readonly int? MaxOutstanding;
    public readonly ScheduleFullBehaviorCode? FullBehavior;
    public readonly int? ExpireAfterSeconds;
    public readonly ScheduleExpireActionCode? ExpireAction;
    public readonly DateTime? NextOccurrenceAtUtc;
    public readonly ScheduleEvaluationStatusCode? EvaluationStatus;
    public readonly TenantStatusCode? TenantStatus;
    public readonly DateTime NowUtc;

    public GetScheduleUpsertTargetResponse(
        int NamespaceId,
        NamespaceStatusCode NamespaceStatus,
        int? DefinitionId,
        DefinitionStatusCode? DefinitionStatus,
        ScheduledDeliveryCode? ScheduledDelivery,
        TenantRequirementCode? TenantRequirement,
        byte? DefinitionInputFormatId,
        byte? DefaultInputFormatId,
        int? DeadlineSeconds,
        string? LaneName,
        int? ScheduleId,
        ScheduleOriginCode? ScheduleOrigin,
        ScheduleStatusCode? ScheduleStatus,
        ScheduleExpressionKindCode? ExpressionKind,
        DateTime? IntervalAnchorAtUtc,
        string? TimingFingerprint,
        int? MaxOutstanding,
        ScheduleFullBehaviorCode? FullBehavior,
        int? ExpireAfterSeconds,
        ScheduleExpireActionCode? ExpireAction,
        DateTime? NextOccurrenceAtUtc,
        ScheduleEvaluationStatusCode? EvaluationStatus,
        TenantStatusCode? TenantStatus,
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
