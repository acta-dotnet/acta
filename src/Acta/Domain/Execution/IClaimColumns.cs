namespace Acta;

/// <summary>
/// The claimed-job columns both claim statements return, so <see cref="ClaimedJob.From"/> reads a <c>ClaimJobs</c> or a
/// <c>ClaimJob</c> row. <see cref="JobId"/> is null only on the claim scan's empty-claim horizon sentinel row.
/// </summary>
internal interface IClaimColumns
{
    long? JobId { get; }

    JobRef? JobRef { get; }

    JobKindCode? JobKindCode { get; }

    int? DefinitionId { get; }

    long? ParentJobId { get; }

    int? TenantId { get; }

    string? CorrelationKey { get; }

    string? ConcurrencyKey { get; }

    byte? InputFormatId { get; }

    byte[]? Input { get; }

    EventRecordingCode? EventRecordingCode { get; }

    long? LaneId { get; }

    JobPriorityCode? JobPriorityCode { get; }

    DateTime? NextRunAtUtc { get; }

    long? ExecutionNumber { get; }

    int? FailureCount { get; }

    DateTime? CreatedAtUtc { get; }

    DateTime? DbNowUtc { get; }
}
