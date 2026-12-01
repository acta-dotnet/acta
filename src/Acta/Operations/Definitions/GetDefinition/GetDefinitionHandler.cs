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
            cmd => cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Definition.DefinitionId, definitionId)),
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
internal sealed record GetDefinitionRow(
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
);
