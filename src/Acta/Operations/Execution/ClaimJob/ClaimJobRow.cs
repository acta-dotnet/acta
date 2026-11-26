namespace Acta;

/// <summary>The claimed row of a by-id claim: the claim scan's columns, in its order, without the horizon.</summary>
[DbProjection]
internal sealed record ClaimJobRow(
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
    long? LaneId,
    long? ParentJobId,
    int? ScheduleId
) : IClaimColumns;
