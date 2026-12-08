namespace Acta;

/// <summary>
/// One descriptor materialized into the per-definition <c>definitions</c> column values. Null policy
/// overrides resolve to their framework defaults here, C#-side, so the providers cannot drift; the dialect
/// binds the row into its native batch shape (TVP on SQL Server, typed arrays on PostgreSQL) verbatim.
/// </summary>
internal sealed class DefinitionValues
{
    public readonly string DefinitionName;
    public readonly byte JobPriorityCode;
    public readonly int MaxAttempts;
    public readonly int? ConcurrencyLimit;
    public readonly string? RateLimit;
    public readonly string? RateName;
    public readonly string? LaneName;
    public readonly string Backoff;
    public readonly int ExecutionTimeoutSeconds;
    public readonly int DeadlineSeconds;
    public readonly byte DeadlineBehaviorCode;
    public readonly int JobRetentionSeconds;
    public readonly string InputTypeName;
    public readonly string? ResultTypeName;
    public readonly byte InputFormatId;
    public readonly string InputFormatName;
    public readonly byte ResultFormatId;
    public readonly string ResultFormatName;
    public readonly byte EventRecordingCode;
    public readonly byte AlertProfileCode;
    public readonly byte FiringFailurePolicyCode;
    public readonly byte ScheduledDeliveryCode;
    public readonly byte DefaultInputFormatId;
    public readonly ReadOnlyMemory<byte> DefaultInput;
    public readonly byte TenantRequirementCode;
    public readonly string? AlertChannelName;
    public readonly string? RunbookUrl;
    public readonly string? DisplayName;
    public readonly string? Description;
    public readonly string DefinitionHash;
    public readonly string Manifest;
    public readonly string? InputTemplateJson;

    public DefinitionValues(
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
    )
    {
        this.DefinitionName = DefinitionName;
        this.JobPriorityCode = JobPriorityCode;
        this.MaxAttempts = MaxAttempts;
        this.ConcurrencyLimit = ConcurrencyLimit;
        this.RateLimit = RateLimit;
        this.RateName = RateName;
        this.LaneName = LaneName;
        this.Backoff = Backoff;
        this.ExecutionTimeoutSeconds = ExecutionTimeoutSeconds;
        this.DeadlineSeconds = DeadlineSeconds;
        this.DeadlineBehaviorCode = DeadlineBehaviorCode;
        this.JobRetentionSeconds = JobRetentionSeconds;
        this.InputTypeName = InputTypeName;
        this.ResultTypeName = ResultTypeName;
        this.InputFormatId = InputFormatId;
        this.InputFormatName = InputFormatName;
        this.ResultFormatId = ResultFormatId;
        this.ResultFormatName = ResultFormatName;
        this.EventRecordingCode = EventRecordingCode;
        this.AlertProfileCode = AlertProfileCode;
        this.FiringFailurePolicyCode = FiringFailurePolicyCode;
        this.ScheduledDeliveryCode = ScheduledDeliveryCode;
        this.DefaultInputFormatId = DefaultInputFormatId;
        this.DefaultInput = DefaultInput;
        this.TenantRequirementCode = TenantRequirementCode;
        this.AlertChannelName = AlertChannelName;
        this.RunbookUrl = RunbookUrl;
        this.DisplayName = DisplayName;
        this.Description = Description;
        this.DefinitionHash = DefinitionHash;
        this.Manifest = Manifest;
        this.InputTemplateJson = InputTemplateJson;
    }
}
