namespace Acta;

/// <summary>
/// <see cref="IDefinitions.UpdateOverridesAsync"/>: validates the override set, resolves the natural key,
/// then writes only the override columns, version-guarded, with the policy-changed event. When the
/// definition is on a rate meter, the routine carries the same rate override to every definition sharing it.
/// </summary>
internal sealed class UpdateDefinitionOverridesHandler(GetDefinitionIdHandler getDefinitionId, IDbSession session)
{
    public async Task<UpdateDefinitionOverridesResponse> HandleAsync(UpdateDefinitionOverridesCommand command, CancellationToken ct)
    {
        var overrides = Normalize(command.Overrides);
        if (
            await getDefinitionId.HandleAsync(new GetDefinitionIdQuery(command.JobNamespace, command.JobName), ct)
            is not { DefinitionId: var definitionId }
        )
        {
            return new UpdateDefinitionOverridesResponse(ControlAction.NotFound, null);
        }

        var row = await session.ExecuteOneAsync(
            new StoreCommand("UpdateDefinitionOverrides"),
            cmd =>
            {
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Definition.DefinitionId, definitionId));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Definition.Version, command.ExpectedVersion));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Definition.JobPriorityCodeOverride, overrides.Priority));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Definition.MaxAttemptsOverride, overrides.MaxAttempts));
                cmd.Parameters.Add(
                    session.Dialect.CreateParameter(ActaSchema.Definition.ConcurrencyLimitOverride, overrides.ConcurrencyLimit)
                );
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Definition.RateLimitOverride, overrides.RateLimit));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Definition.BackoffOverride, overrides.Backoff));
                cmd.Parameters.Add(
                    session.Dialect.CreateParameter(
                        ActaSchema.Definition.ExecutionTimeoutSecondsOverride,
                        overrides.ExecutionTimeoutSeconds
                    )
                );
                cmd.Parameters.Add(
                    session.Dialect.CreateParameter(ActaSchema.Definition.DeadlineSecondsOverride, overrides.DeadlineSeconds)
                );
                cmd.Parameters.Add(
                    session.Dialect.CreateParameter(ActaSchema.Definition.DeadlineBehaviorCodeOverride, overrides.DeadlineBehavior)
                );
                cmd.Parameters.Add(
                    session.Dialect.CreateParameter(ActaSchema.Definition.RetentionSecondsOverride, overrides.JobRetentionSeconds)
                );
                cmd.Parameters.Add(
                    session.Dialect.CreateParameter(ActaSchema.Definition.EventRecordingCodeOverride, overrides.EventRecording)
                );
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Definition.AlertProfileCodeOverride, overrides.AlertProfile));
                cmd.Parameters.Add(
                    session.Dialect.CreateParameter(ActaSchema.Definition.AlertChannelNameOverride, overrides.AlertChannelName)
                );
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Definition.RunbookUrlOverride, overrides.RunbookUrl));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Definition.DisplayNameOverride, overrides.DisplayName));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Definition.DescriptionOverride, overrides.Description));
                cmd.AddOperatorAudit(session.Dialect, command.Actor, command.ReasonMessage);
            },
            DbProjectionResolver.Resolve<UpdateDefinitionOverridesRow>(),
            ct
        );

        return new UpdateDefinitionOverridesResponse(row.Action.ToControlAction(), row.Version);
    }

    /// <summary>
    /// Rejects an override that would fail worse downstream, and canonicalizes the rest: the alert channel
    /// as kebab, and the free-form display name and description cut to their columns like every other
    /// operator-supplied message, so an over-length value never surfaces as a provider write error.
    /// </summary>
    internal static DefinitionPolicyOverrides Normalize(DefinitionPolicyOverrides overrides)
    {
        ArgumentNullException.ThrowIfNull(overrides);

        // Unspecified says nothing, so it overrides nothing: the definition's own value applies.
        if (overrides.Priority == JobPriorityCode.Unspecified)
        {
            overrides = overrides with { Priority = null };
        }
        if (overrides.AlertProfile == AlertProfileCode.Unspecified)
        {
            overrides = overrides with { AlertProfile = null };
        }
        if (overrides.DeadlineBehavior == DeadlineBehaviorCode.Unspecified)
        {
            overrides = overrides with { DeadlineBehavior = null };
        }
        if (overrides.EventRecording == EventRecordingCode.Unspecified)
        {
            overrides = overrides with { EventRecording = null };
        }
        // A code with no member is stored and then read by nothing: no claim reads a priority outside the bands, so every
        // later job of the definition would wait for good, and the reads that name a code would fail on it.
        if (overrides.Priority is { } priority && !Enum.IsDefined(priority))
        {
            throw new ArgumentOutOfRangeException(nameof(overrides), $"Priority override {(int)priority} is not a priority band.");
        }
        if (overrides.DeadlineBehavior is { } behavior && !Enum.IsDefined(behavior))
        {
            throw new ArgumentOutOfRangeException(
                nameof(overrides),
                $"DeadlineBehavior override {(int)behavior} is not a deadline behavior."
            );
        }
        if (overrides.AlertProfile is { } profile && !Enum.IsDefined(profile))
        {
            throw new ArgumentOutOfRangeException(nameof(overrides), $"AlertProfile override {(int)profile} is not an alert profile.");
        }
        // A level with no member would record nothing, not even the failures an alert profile reads.
        if (overrides.EventRecording is { } recording && !Enum.IsDefined(recording))
        {
            throw new ArgumentOutOfRangeException(
                nameof(overrides),
                $"EventRecording override {(int)recording} is not a recording level: use Failures or Audit."
            );
        }

        if (overrides.MaxAttempts is <= 0 or > JobDefinitionRegistration.MaxMaxAttempts)
        {
            throw new ArgumentOutOfRangeException(
                nameof(overrides),
                $"MaxAttempts override must be between 1 and {JobDefinitionRegistration.MaxMaxAttempts}."
            );
        }
        if (
            overrides.ConcurrencyLimit is < JobDefinitionRegistration.MinConcurrencyLimit or > JobDefinitionRegistration.MaxConcurrencyLimit
        )
        {
            throw new ArgumentOutOfRangeException(
                nameof(overrides),
                $"ConcurrencyLimit override must be between {JobDefinitionRegistration.MinConcurrencyLimit} "
                    + $"and {JobDefinitionRegistration.MaxConcurrencyLimit}."
            );
        }
        // A rate is a DSL value like Backoff, so a malformed override is REJECTED rather than coerced:
        // the meter would otherwise silently stop metering.
        if (overrides.RateLimit is { } rateLimit && !RateLimitSpec.TryParse(rateLimit, out _, out var rateError))
        {
            throw new ArgumentException($"RateLimit override \"{rateLimit}\" is not a rate limit. {rateError}", nameof(overrides));
        }
        if (overrides.ExecutionTimeoutSeconds is <= 0 or > JobDefinitionRegistration.MaxExecutionTimeoutSeconds)
        {
            throw new ArgumentOutOfRangeException(
                nameof(overrides),
                $"ExecutionTimeoutSeconds override must be between 1 and {JobDefinitionRegistration.MaxExecutionTimeoutSeconds}."
            );
        }
        if (overrides.DeadlineSeconds is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(overrides), "DeadlineSeconds override cannot be negative.");
        }
        if (overrides.JobRetentionSeconds is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(overrides), "JobRetentionSeconds override cannot be negative.");
        }

        if (overrides.AlertChannelName is { } alertChannelName)
        {
            overrides = overrides with
            {
                AlertChannelName = NameSyntax.Canonicalize(
                    alertChannelName,
                    nameof(overrides.AlertChannelName),
                    maxLength: ActaTextLimits.AlertChannelName
                ),
            };
        }

        // Backoff is a DSL expression, not a canonicalized identifier: an invalid or over-length value
        // is REJECTED outright (never truncated or silently coerced) so a bad override never lands.
        if (overrides.Backoff is { } backoff && !JobDefinitionRegistration.IsBackoff(backoff))
        {
            throw new ArgumentException(
                $"Backoff override \"{backoff}\" must be a valid Acta backoff expression of at most {ActaTextLimits.DefinitionBackoff} characters.",
                nameof(overrides)
            );
        }

        // RunbookUrl is a link an operator will click from an alert, bound for an ASCII column: a
        // truncated URL is a broken one and a non-ASCII value fails or mangles per provider, so both
        // are rejected like Backoff rather than silently coerced.
        if (overrides.RunbookUrl is { } url && !JobDefinitionRegistration.IsRunbookUrl(url))
        {
            throw new ArgumentException(
                $"RunbookUrl override must be at most {ActaTextLimits.DefinitionRunbookUrl} printable ASCII characters.",
                nameof(overrides)
            );
        }

        return overrides with
        {
            DisplayName = overrides.DisplayName.Truncate(ActaTextLimits.DefinitionDisplayName),
            Description = overrides.Description.Truncate(ActaTextLimits.DefinitionDescription),
        };
    }
}

/// <summary>The action the override routine took and the definition's version after it, its single result row.</summary>
[DbProjection(ByName = true)]
internal sealed record UpdateDefinitionOverridesRow(DefinitionOverrideAction Action, long? Version);
