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
                cmd.Add(session.Dialect, ActaSchema.Definition.DefinitionId, definitionId);
                cmd.Add(session.Dialect, ActaSchema.Definition.Version, command.ExpectedVersion);
                cmd.Add(session.Dialect, ActaSchema.Definition.JobPriorityCodeOverride, overrides.Priority);
                cmd.Add(session.Dialect, ActaSchema.Definition.MaxAttemptsOverride, overrides.MaxAttempts);
                cmd.Add(session.Dialect, ActaSchema.Definition.ConcurrencyLimitOverride, overrides.ConcurrencyLimit);
                cmd.Add(session.Dialect, ActaSchema.Definition.RateLimitOverride, overrides.RateLimit);
                cmd.Add(session.Dialect, ActaSchema.Definition.BackoffOverride, overrides.Backoff);
                cmd.Add(session.Dialect, ActaSchema.Definition.ExecutionTimeoutSecondsOverride, overrides.ExecutionTimeoutSeconds);
                cmd.Add(session.Dialect, ActaSchema.Definition.DeadlineSecondsOverride, overrides.DeadlineSeconds);
                cmd.Add(session.Dialect, ActaSchema.Definition.DeadlineBehaviorCodeOverride, overrides.DeadlineBehavior);
                cmd.Add(session.Dialect, ActaSchema.Definition.RetentionSecondsOverride, overrides.JobRetentionSeconds);
                cmd.Add(session.Dialect, ActaSchema.Definition.EventRecordingCodeOverride, overrides.EventRecording);
                cmd.Add(session.Dialect, ActaSchema.Definition.AlertProfileCodeOverride, overrides.AlertProfile);
                cmd.Add(session.Dialect, ActaSchema.Definition.AlertChannelNameOverride, overrides.AlertChannelName);
                cmd.Add(session.Dialect, ActaSchema.Definition.RunbookUrlOverride, overrides.RunbookUrl);
                cmd.Add(session.Dialect, ActaSchema.Definition.DisplayNameOverride, overrides.DisplayName);
                cmd.Add(session.Dialect, ActaSchema.Definition.DescriptionOverride, overrides.Description);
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
        overrides = overrides with
        {
            Priority = overrides.Priority == JobPriorityCode.Unspecified ? null : overrides.Priority,
            AlertProfile = overrides.AlertProfile == AlertProfileCode.Unspecified ? null : overrides.AlertProfile,
            DeadlineBehavior = overrides.DeadlineBehavior == DeadlineBehaviorCode.Unspecified ? null : overrides.DeadlineBehavior,
            EventRecording = overrides.EventRecording == EventRecordingCode.Unspecified ? null : overrides.EventRecording,
        };
        // A code with no member is stored and then read by nothing: no claim reads a priority outside the bands, so every
        // later job of the definition would wait for good, and the reads that name a code would fail on it.
        RequireDefined(overrides.Priority, nameof(overrides), "Priority", "a priority band");
        RequireDefined(overrides.DeadlineBehavior, nameof(overrides), "DeadlineBehavior", "a deadline behavior");
        RequireDefined(overrides.AlertProfile, nameof(overrides), "AlertProfile", "an alert profile");
        // A level with no member would record nothing, not even the failures an alert profile reads.
        RequireDefined(overrides.EventRecording, nameof(overrides), "EventRecording", "a recording level: use Failures or Audit");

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
                    maxLength: TextLimits.AlertChannelName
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
                $"RunbookUrl override must be at most {TextLimits.RunbookUrl} printable ASCII characters.",
                nameof(overrides)
            );
        }

        return overrides with
        {
            DisplayName = overrides.DisplayName.Truncate(ActaTextLimits.DefinitionDisplayName),
            Description = overrides.Description.Truncate(ActaTextLimits.DefinitionDescription),
        };
    }

    private static void RequireDefined<TCode>(TCode? code, string paramName, string name, string what)
        where TCode : struct, Enum
    {
        if (code is { } value && !Enum.IsDefined(value))
        {
            throw new ArgumentOutOfRangeException(paramName, $"{name} override {value:D} is not {what}.");
        }
    }
}

/// <summary>The action the override routine took and the definition's version after it, its single result row.</summary>
[DbProjection(ByName = true)]
internal sealed class UpdateDefinitionOverridesRow
{
    public readonly DefinitionOverrideAction Action;
    public readonly long? Version;

    public UpdateDefinitionOverridesRow(DefinitionOverrideAction Action, long? Version)
    {
        this.Action = Action;
        this.Version = Version;
    }
}
