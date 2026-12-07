namespace Acta;

/// <summary>
/// Target snapshot read under the namespace exclusive schedule lock before planning and applying a dynamic schedule upsert.
/// </summary>
[DbProjection(ByName = true)]
internal sealed record GetScheduleUpsertTargetResponse(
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
    DateTime? PausedUntilUtc,
    long? ScheduleVersion,
    int? MaxOutstanding,
    ScheduleFullBehaviorCode? FullBehavior,
    int? ExpireAfterSeconds,
    ScheduleExpireActionCode? ExpireAction,
    DateTime? NextOccurrenceAtUtc,
    ScheduleEvaluationStatusCode? EvaluationStatus,
    int? TenantId,
    TenantStatusCode? TenantStatus,
    DateTime NowUtc
);
