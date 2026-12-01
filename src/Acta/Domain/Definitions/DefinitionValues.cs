namespace Acta;

/// <summary>
/// One descriptor materialized into the per-definition <c>definitions</c> column values. Null policy
/// overrides resolve to their framework defaults here, C#-side, so the providers cannot drift; the dialect
/// binds the row into its native batch shape (TVP on SQL Server, typed arrays on PostgreSQL) verbatim.
/// </summary>
internal sealed record DefinitionValues(
    string DefinitionName,
    byte JobPriorityCode,
    int MaxAttempts,
    int? ConcurrencyLimit,
    string? RateLimit,
    string? RateName,
    string? LaneName,
    string Backoff,
    int ExecutionTimeoutSeconds,
    int DeadlineSeconds,
    byte DeadlineBehaviorCode,
    int JobRetentionSeconds,
    string InputTypeName,
    string? ResultTypeName,
    byte InputFormatId,
    string InputFormatName,
    byte ResultFormatId,
    string ResultFormatName,
    byte EventRecordingCode,
    byte AlertProfileCode,
    byte FiringFailurePolicyCode,
    byte ScheduledDeliveryCode,
    byte DefaultInputFormatId,
    ReadOnlyMemory<byte> DefaultInput,
    byte TenantRequirementCode,
    string? AlertChannelName,
    string? RunbookUrl,
    string? DisplayName,
    string? Description,
    string DefinitionHash,
    string Manifest,
    string? InputTemplateJson
);
