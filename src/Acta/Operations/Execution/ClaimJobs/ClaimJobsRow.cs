namespace Acta;

/// <summary>One row of the claim scan; the horizon sentinel row carries a null <see cref="JobId"/>.</summary>
[DbProjection]
internal sealed record ClaimJobsRow(
    long? JobId,
    int? DefinitionId,
    long? ExecutionNumber,
    string? IdempotencyKey,
    JobKindCode? JobKindCode,
    string? CorrelationKey,
    string? ConcurrencyKey,
    byte? InputFormatId,
    byte[]? Input,
    DateTime? NextRunAtUtc,
    DateTime? CreatedAtUtc,
    int? FailureCount,
    JobRef? JobRef,
    int? TenantId,
    DateTime? DbNowUtc,
    DateTime? NextReadyAtUtc,
    long? LaneId,
    long? ParentJobId,
    int? ScheduleId
) : IClaimColumns;
