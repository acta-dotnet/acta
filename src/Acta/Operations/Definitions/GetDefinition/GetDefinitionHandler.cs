namespace Acta;

/// <summary>
/// <see cref="IDefinitions.GetAsync"/>: resolves the natural key, then reads the row by id and gathers its override columns into
/// the one overrides value the update takes.
/// </summary>
internal sealed class GetDefinitionHandler(GetDefinitionIdHandler getDefinitionId, IDbSession session)
{
    public async Task<GetDefinitionResponse?> HandleAsync(GetDefinitionQuery query, CancellationToken ct)
    {
        if (
            await getDefinitionId.HandleAsync(new GetDefinitionIdQuery(query.JobNamespace, query.JobName), ct)
            is not { DefinitionId: var definitionId }
        )
        {
            return null;
        }

        var row = await session.QuerySingleAsync(
            "GetDefinition",
            cmd => cmd.Add(session.Dialect, ActaSchema.Definition.DefinitionId, definitionId),
            DbProjectionResolver.Resolve<GetDefinitionRow>(),
            ct
        );
        if (row is null)
        {
            return null;
        }

        return new GetDefinitionResponse(
            row.DefinitionId,
            row.JobNamespace,
            row.JobName,
            row.Status,
            row.DefinitionHash,
            row.CreatedDeploymentVersion,
            row.InputTypeName,
            row.InputFormatId,
            row.InputFormatName,
            row.ResultTypeName,
            row.ResultFormatId,
            row.ResultFormatName,
            row.Priority,
            row.PriorityEffective,
            row.MaxAttempts,
            row.MaxAttemptsEffective,
            row.ConcurrencyLimit,
            row.ConcurrencyLimitEffective,
            row.RateLimit,
            row.RateLimitEffective,
            row.RateName,
            row.Lane,
            row.Backoff,
            row.BackoffEffective,
            row.ExecutionTimeoutSeconds,
            row.ExecutionTimeoutSecondsEffective,
            row.DeadlineSeconds,
            row.DeadlineSecondsEffective,
            row.DeadlineBehavior,
            row.DeadlineBehaviorEffective,
            row.JobRetentionSeconds,
            row.JobRetentionSecondsEffective,
            row.EventRecording,
            row.EventRecordingEffective,
            row.AlertProfile,
            row.AlertProfileEffective,
            row.FiringFailurePolicy,
            row.ScheduledDelivery,
            row.AlertChannelName,
            row.AlertChannelNameEffective,
            row.RunbookUrl,
            row.RunbookUrlEffective,
            row.DisplayName,
            row.DisplayNameEffective,
            row.Description,
            row.DescriptionEffective,
            new DefinitionPolicyOverrides(
                row.PriorityOverride,
                row.MaxAttemptsOverride,
                row.ConcurrencyLimitOverride,
                row.RateLimitOverride,
                row.BackoffOverride,
                row.ExecutionTimeoutSecondsOverride,
                row.DeadlineSecondsOverride,
                row.DeadlineBehaviorOverride,
                row.JobRetentionSecondsOverride,
                row.EventRecordingOverride,
                row.AlertProfileOverride,
                row.AlertChannelNameOverride,
                row.RunbookUrlOverride,
                row.DisplayNameOverride,
                row.DescriptionOverride
            ),
            row.CreatedAtUtc,
            row.ModifiedAtUtc,
            row.Version
        );
    }
}

/// <summary>The definitions row as GetDefinition reads it: each policy as its declared, override, and effective column.</summary>
[DbProjection]
internal sealed class GetDefinitionRow
{
    public readonly int DefinitionId;
    public readonly string JobNamespace;
    public readonly string JobName;
    public readonly DefinitionStatusCode Status;
    public readonly string DefinitionHash;
    public readonly string CreatedDeploymentVersion;
    public readonly string InputTypeName;
    public readonly byte InputFormatId;
    public readonly string InputFormatName;
    public readonly string? ResultTypeName;
    public readonly byte ResultFormatId;
    public readonly string ResultFormatName;
    public readonly JobPriorityCode Priority;
    public readonly JobPriorityCode? PriorityOverride;
    public readonly JobPriorityCode PriorityEffective;
    public readonly int MaxAttempts;
    public readonly int? MaxAttemptsOverride;
    public readonly int MaxAttemptsEffective;
    public readonly int? ConcurrencyLimit;
    public readonly int? ConcurrencyLimitOverride;
    public readonly int? ConcurrencyLimitEffective;
    public readonly string? RateLimit;
    public readonly string? RateLimitOverride;
    public readonly string? RateLimitEffective;
    public readonly string? RateName;
    public readonly string? Lane;
    public readonly string Backoff;
    public readonly string? BackoffOverride;
    public readonly string BackoffEffective;
    public readonly int ExecutionTimeoutSeconds;
    public readonly int? ExecutionTimeoutSecondsOverride;
    public readonly int ExecutionTimeoutSecondsEffective;
    public readonly int DeadlineSeconds;
    public readonly int? DeadlineSecondsOverride;
    public readonly int DeadlineSecondsEffective;
    public readonly DeadlineBehaviorCode DeadlineBehavior;
    public readonly DeadlineBehaviorCode? DeadlineBehaviorOverride;
    public readonly DeadlineBehaviorCode DeadlineBehaviorEffective;
    public readonly int JobRetentionSeconds;
    public readonly int? JobRetentionSecondsOverride;
    public readonly int JobRetentionSecondsEffective;
    public readonly EventRecordingCode EventRecording;
    public readonly EventRecordingCode? EventRecordingOverride;
    public readonly EventRecordingCode EventRecordingEffective;
    public readonly AlertProfileCode AlertProfile;
    public readonly AlertProfileCode? AlertProfileOverride;
    public readonly AlertProfileCode AlertProfileEffective;
    public readonly FiringFailurePolicyCode FiringFailurePolicy;
    public readonly ScheduledDeliveryCode ScheduledDelivery;
    public readonly string? AlertChannelName;
    public readonly string? AlertChannelNameOverride;
    public readonly string? AlertChannelNameEffective;
    public readonly string? RunbookUrl;
    public readonly string? RunbookUrlOverride;
    public readonly string? RunbookUrlEffective;
    public readonly string? DisplayName;
    public readonly string? DisplayNameOverride;
    public readonly string? DisplayNameEffective;
    public readonly string? Description;
    public readonly string? DescriptionOverride;
    public readonly string? DescriptionEffective;
    public readonly DateTime CreatedAtUtc;
    public readonly DateTime ModifiedAtUtc;
    public readonly long Version;

    public GetDefinitionRow(
        int DefinitionId,
        string JobNamespace,
        string JobName,
        DefinitionStatusCode Status,
        string DefinitionHash,
        string CreatedDeploymentVersion,
        string InputTypeName,
        byte InputFormatId,
        string InputFormatName,
        string? ResultTypeName,
        byte ResultFormatId,
        string ResultFormatName,
        JobPriorityCode Priority,
        JobPriorityCode? PriorityOverride,
        JobPriorityCode PriorityEffective,
        int MaxAttempts,
        int? MaxAttemptsOverride,
        int MaxAttemptsEffective,
        int? ConcurrencyLimit,
        int? ConcurrencyLimitOverride,
        int? ConcurrencyLimitEffective,
        string? RateLimit,
        string? RateLimitOverride,
        string? RateLimitEffective,
        string? RateName,
        string? Lane,
        string Backoff,
        string? BackoffOverride,
        string BackoffEffective,
        int ExecutionTimeoutSeconds,
        int? ExecutionTimeoutSecondsOverride,
        int ExecutionTimeoutSecondsEffective,
        int DeadlineSeconds,
        int? DeadlineSecondsOverride,
        int DeadlineSecondsEffective,
        DeadlineBehaviorCode DeadlineBehavior,
        DeadlineBehaviorCode? DeadlineBehaviorOverride,
        DeadlineBehaviorCode DeadlineBehaviorEffective,
        int JobRetentionSeconds,
        int? JobRetentionSecondsOverride,
        int JobRetentionSecondsEffective,
        EventRecordingCode EventRecording,
        EventRecordingCode? EventRecordingOverride,
        EventRecordingCode EventRecordingEffective,
        AlertProfileCode AlertProfile,
        AlertProfileCode? AlertProfileOverride,
        AlertProfileCode AlertProfileEffective,
        FiringFailurePolicyCode FiringFailurePolicy,
        ScheduledDeliveryCode ScheduledDelivery,
        string? AlertChannelName,
        string? AlertChannelNameOverride,
        string? AlertChannelNameEffective,
        string? RunbookUrl,
        string? RunbookUrlOverride,
        string? RunbookUrlEffective,
        string? DisplayName,
        string? DisplayNameOverride,
        string? DisplayNameEffective,
        string? Description,
        string? DescriptionOverride,
        string? DescriptionEffective,
        DateTime CreatedAtUtc,
        DateTime ModifiedAtUtc,
        long Version
    )
    {
        this.DefinitionId = DefinitionId;
        this.JobNamespace = JobNamespace;
        this.JobName = JobName;
        this.Status = Status;
        this.DefinitionHash = DefinitionHash;
        this.CreatedDeploymentVersion = CreatedDeploymentVersion;
        this.InputTypeName = InputTypeName;
        this.InputFormatId = InputFormatId;
        this.InputFormatName = InputFormatName;
        this.ResultTypeName = ResultTypeName;
        this.ResultFormatId = ResultFormatId;
        this.ResultFormatName = ResultFormatName;
        this.Priority = Priority;
        this.PriorityOverride = PriorityOverride;
        this.PriorityEffective = PriorityEffective;
        this.MaxAttempts = MaxAttempts;
        this.MaxAttemptsOverride = MaxAttemptsOverride;
        this.MaxAttemptsEffective = MaxAttemptsEffective;
        this.ConcurrencyLimit = ConcurrencyLimit;
        this.ConcurrencyLimitOverride = ConcurrencyLimitOverride;
        this.ConcurrencyLimitEffective = ConcurrencyLimitEffective;
        this.RateLimit = RateLimit;
        this.RateLimitOverride = RateLimitOverride;
        this.RateLimitEffective = RateLimitEffective;
        this.RateName = RateName;
        this.Lane = Lane;
        this.Backoff = Backoff;
        this.BackoffOverride = BackoffOverride;
        this.BackoffEffective = BackoffEffective;
        this.ExecutionTimeoutSeconds = ExecutionTimeoutSeconds;
        this.ExecutionTimeoutSecondsOverride = ExecutionTimeoutSecondsOverride;
        this.ExecutionTimeoutSecondsEffective = ExecutionTimeoutSecondsEffective;
        this.DeadlineSeconds = DeadlineSeconds;
        this.DeadlineSecondsOverride = DeadlineSecondsOverride;
        this.DeadlineSecondsEffective = DeadlineSecondsEffective;
        this.DeadlineBehavior = DeadlineBehavior;
        this.DeadlineBehaviorOverride = DeadlineBehaviorOverride;
        this.DeadlineBehaviorEffective = DeadlineBehaviorEffective;
        this.JobRetentionSeconds = JobRetentionSeconds;
        this.JobRetentionSecondsOverride = JobRetentionSecondsOverride;
        this.JobRetentionSecondsEffective = JobRetentionSecondsEffective;
        this.EventRecording = EventRecording;
        this.EventRecordingOverride = EventRecordingOverride;
        this.EventRecordingEffective = EventRecordingEffective;
        this.AlertProfile = AlertProfile;
        this.AlertProfileOverride = AlertProfileOverride;
        this.AlertProfileEffective = AlertProfileEffective;
        this.FiringFailurePolicy = FiringFailurePolicy;
        this.ScheduledDelivery = ScheduledDelivery;
        this.AlertChannelName = AlertChannelName;
        this.AlertChannelNameOverride = AlertChannelNameOverride;
        this.AlertChannelNameEffective = AlertChannelNameEffective;
        this.RunbookUrl = RunbookUrl;
        this.RunbookUrlOverride = RunbookUrlOverride;
        this.RunbookUrlEffective = RunbookUrlEffective;
        this.DisplayName = DisplayName;
        this.DisplayNameOverride = DisplayNameOverride;
        this.DisplayNameEffective = DisplayNameEffective;
        this.Description = Description;
        this.DescriptionOverride = DescriptionOverride;
        this.DescriptionEffective = DescriptionEffective;
        this.CreatedAtUtc = CreatedAtUtc;
        this.ModifiedAtUtc = ModifiedAtUtc;
        this.Version = Version;
    }
}
