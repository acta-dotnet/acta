using System.Collections.Generic;
using Microsoft.CodeAnalysis;
using static Acta.Generators.ActaManifestGenerator;
using static Acta.Generators.JobPolicyValues;

namespace Acta.Generators;

/// <summary>Reads a <c>[Job]</c> attribute's named arguments into the definition policy the descriptor carries.</summary>
internal static class JobPolicyReader
{
    /// <summary>
    /// Framework defaults: keep aligned with JobAttribute's defaults.
    /// </summary>
    internal const int DefaultMaxAttempts = 15;

    /// <summary>The largest MaxAttempts the runtime registers, <c>JobDefinitionRegistration.MaxMaxAttempts</c>.</summary>
    internal const int MaxMaxAttempts = short.MaxValue;

    /// <summary>The longest ExecutionTimeout the runtime registers, <c>JobDefinitionRegistration.MaxExecutionTimeoutSeconds</c>.</summary>
    internal const int MaxExecutionTimeoutSeconds = int.MaxValue / 1000;

    /// <summary>
    /// The declared concurrency limit's range, the same 1..1024 band JobsOptions allows for
    /// MaxConcurrentExecutors: a limit above the largest possible executor pool cannot bind.
    /// </summary>
    internal const int MinConcurrencyLimit = 1;
    internal const int MaxConcurrencyLimit = 1024;
    internal const string DefaultPriorityName = "Normal";
    internal const string DefaultEventRecordingName = "Audit";
    internal const string DefaultAlertProfileName = "OnFailure";
    internal const string DefaultFiringFailurePolicyName = "Continue";
    internal const string DefaultScheduledDeliveryName = "PerOccurrence";

    internal static PolicyDraft ReadAttributePolicy(AttributeData attr, List<DiagnosticRecord> diagnostics, Location location)
    {
        var draft = new PolicyDraft();
        foreach (var named in attr.NamedArguments)
        {
            ReadArgument(named, draft, diagnostics, location);
        }

        // ACTA0132: `Format` is the both-sides shorthand; pairing it with a per-side override is
        // ambiguous. The void-result and unknown-name variants are raised later, where the handler's
        // result shape and the validated format set are known.
        if (draft.Format is not null)
        {
            if (draft.InputFormat is not null)
            {
                diagnostics.Add(ManifestDiagnostics.PayloadFormatConflict("InputFormat", location));
            }
            if (draft.ResultFormat is not null)
            {
                diagnostics.Add(ManifestDiagnostics.PayloadFormatConflict("ResultFormat", location));
            }
        }

        return draft;
    }

    /// <summary>The policy as the named arguments fill it in, starting from the framework defaults.</summary>
    internal sealed class PolicyDraft
    {
        public string? Format { get; set; }
        public string? InputFormat { get; set; }
        public string? ResultFormat { get; set; }
        public string PriorityName { get; set; } = DefaultPriorityName;
        public int MaxAttempts { get; set; } = DefaultMaxAttempts;
        public int? ConcurrencyLimit { get; set; }
        public string? RateLimit { get; set; }
        public string? RateName { get; set; }
        public string? Lane { get; set; }
        public string EventRecordingName { get; set; } = DefaultEventRecordingName;
        public string AlertProfileName { get; set; } = DefaultAlertProfileName;
        public string FiringFailurePolicyName { get; set; } = DefaultFiringFailurePolicyName;
        public string ScheduledDeliveryName { get; set; } = DefaultScheduledDeliveryName;
        public byte TenantRequirementId { get; set; } = 10;
        public string? BackoffExpression { get; set; }
        public int? ExecutionTimeoutSeconds { get; set; }
        public int? DeadlineSeconds { get; set; }
        public byte DeadlineBehaviorId { get; set; } = 10;
        public int? RetentionSeconds { get; set; }
        public string? AlertChannelName { get; set; }
        public string? RunbookUrl { get; set; }
        public string? DisplayName { get; set; }
        public string? Description { get; set; }
    }

    /// <summary>
    /// A code argument by its byte: the member's name, or the family's default with an ACTA0105 when the byte names no
    /// member; a value the reader cannot read as a byte leaves <paramref name="current"/> as it was.
    /// </summary>
    private static string ReadCode(
        KeyValuePair<string, TypedConstant> named,
        string fallback,
        string requirement,
        string current,
        List<DiagnosticRecord> diagnostics,
        Location location
    )
    {
        if (!TryGetEnumByte(named.Value, out var id))
        {
            return current;
        }

        var name = DeclarableCodeName(named.Value);
        if (name is null)
        {
            diagnostics.Add(
                ManifestDiagnostics.InvalidPolicyValue(
                    named.Key,
                    id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    requirement,
                    location
                )
            );
        }

        return name ?? fallback;
    }

    private static void ReadArgument(
        KeyValuePair<string, TypedConstant> named,
        PolicyDraft draft,
        List<DiagnosticRecord> diagnostics,
        Location location
    )
    {
        switch (named.Key)
        {
            case "Format":
                draft.Format = NonBlank(named) ?? draft.Format;
                break;

            case "InputFormat":
                draft.InputFormat = NonBlank(named) ?? draft.InputFormat;
                break;

            case "ResultFormat":
                draft.ResultFormat = NonBlank(named) ?? draft.ResultFormat;
                break;

            case "Priority":
                draft.PriorityName = ReadCode(
                    named,
                    DefaultPriorityName,
                    "The value is not a defined `JobPriority`.",
                    draft.PriorityName,
                    diagnostics,
                    location
                );
                break;

            case "EventRecording":
                draft.EventRecordingName = ReadCode(
                    named,
                    DefaultEventRecordingName,
                    "The level is `EventRecording.Failures` or `EventRecording.Audit`.",
                    draft.EventRecordingName,
                    diagnostics,
                    location
                );
                break;

            case "TenantRequirement":
                if (TryGetEnumByte(named.Value, out var tr))
                {
                    if (DeclarableCodeName(named.Value) is null)
                    {
                        diagnostics.Add(
                            ManifestDiagnostics.InvalidPolicyValue(
                                named.Key,
                                tr.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                "The value is not a defined `TenantRequirement`.",
                                location
                            )
                        );
                    }
                    else
                    {
                        draft.TenantRequirementId = tr;
                    }
                }
                break;

            case "AlertProfile":
                draft.AlertProfileName = ReadCode(
                    named,
                    DefaultAlertProfileName,
                    "The value is not a defined `AlertProfile`.",
                    draft.AlertProfileName,
                    diagnostics,
                    location
                );
                break;

            case "FiringFailurePolicy":
                draft.FiringFailurePolicyName = ReadCode(
                    named,
                    DefaultFiringFailurePolicyName,
                    "The policy is `FiringFailurePolicy.Continue` or `FiringFailurePolicy.Pause`.",
                    draft.FiringFailurePolicyName,
                    diagnostics,
                    location
                );
                break;

            case "ScheduledDelivery":
                draft.ScheduledDeliveryName = ReadCode(
                    named,
                    DefaultScheduledDeliveryName,
                    "The delivery is `ScheduledDelivery.Permanent` or `ScheduledDelivery.PerOccurrence`.",
                    draft.ScheduledDeliveryName,
                    diagnostics,
                    location
                );
                break;

            case "DeadlineBehavior":
                if (TryGetEnumByte(named.Value, out var db))
                {
                    draft.DeadlineBehaviorId = db;
                }
                break;

            case "MaxAttempts":
                if (named.Value.Value is int m)
                {
                    if (m is >= 1 and <= MaxMaxAttempts)
                    {
                        draft.MaxAttempts = m;
                    }
                    else
                    {
                        diagnostics.Add(
                            ManifestDiagnostics.InvalidPolicyValue(
                                named.Key,
                                m.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                $"The failure budget is from 1 to {MaxMaxAttempts}; a job that must not give up reschedules with ctx.RescheduleAsync, which charges no failure.",
                                location
                            )
                        );
                    }
                }
                break;

            case "ConcurrencyLimit":
                if (named.Value.Value is int cl)
                {
                    if (cl is >= MinConcurrencyLimit and <= MaxConcurrencyLimit)
                    {
                        draft.ConcurrencyLimit = cl;
                    }
                    else
                    {
                        diagnostics.Add(
                            ManifestDiagnostics.InvalidPolicyValue(
                                named.Key,
                                cl.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                $"The concurrency limit is between {MinConcurrencyLimit} and {MaxConcurrencyLimit}.",
                                location
                            )
                        );
                    }
                }
                break;

            case "RateLimit":
                draft.RateLimit = ReadRateLimit(named, diagnostics, location);
                break;

            case "Backoff":
                draft.BackoffExpression = ReadBackoff(named, diagnostics, location);
                break;

            case "ExecutionTimeout":
                draft.ExecutionTimeoutSeconds = ReadDurationSeconds(named, diagnostics, location);
                if (draft.ExecutionTimeoutSeconds is < 1 or > MaxExecutionTimeoutSeconds)
                {
                    diagnostics.Add(
                        ManifestDiagnostics.InvalidPolicyValue(
                            named.Key,
                            (string)named.Value.Value!,
                            $"An attempt's timeout is from 1 second to {MaxExecutionTimeoutSeconds} seconds, about 24 days; work that takes longer records its parts as steps and yields with ctx.RescheduleAsync.",
                            location
                        )
                    );
                    draft.ExecutionTimeoutSeconds = null;
                }
                break;

            case "Deadline":
                draft.DeadlineSeconds = ReadDurationSeconds(named, diagnostics, location);
                break;

            case "Retention":
                // "never" is the largest retention the column holds, about 68 years. The duration reader the other
                // durations share refuses the word.
                draft.RetentionSeconds =
                    named.Value.Value is string retention && retention.Trim() == "never"
                        ? int.MaxValue
                        : ReadDurationSeconds(named, diagnostics, location);
                break;

            case "RateName":
                draft.RateName = ReadKebabName(
                    named,
                    "Rate names are lowercase kebab-case (`[a-z][a-z0-9-]*`), at most 128 chars.",
                    diagnostics,
                    location
                ) ?? draft.RateName;
                break;

            case "Lane":
                if (named.Value.Value is string ln)
                {
                    if (TryCanonicalizeLane(ln, out var canonicalLane))
                    {
                        draft.Lane = canonicalLane;
                    }
                    else
                    {
                        diagnostics.Add(
                            ManifestDiagnostics.InvalidPolicyValue(
                                named.Key,
                                $"\"{ln}\"",
                                "Lanes are names: `[a-z0-9][a-z0-9_-]*` segments without trailing `-` or `_` joined by `.`, at most 128 chars after trimming and lowercasing, and not the reserved `sys` or under `sys.`.",
                                location
                            )
                        );
                    }
                }
                break;

            case "AlertChannelName":
                draft.AlertChannelName = ReadKebabName(
                    named,
                    "Alert channel names are lowercase kebab-case (`[a-z][a-z0-9-]*`), at most 128 chars.",
                    diagnostics,
                    location
                ) ?? draft.AlertChannelName;
                break;

            case "RunbookUrl":
                draft.RunbookUrl = NonBlank(named) ?? draft.RunbookUrl;
                break;

            case "DisplayName":
                draft.DisplayName = NonBlank(named) ?? draft.DisplayName;
                break;

            case "Description":
                draft.Description = NonBlank(named) ?? draft.Description;
                break;
        }
    }

    /// <summary>A name argument, or null when it is blank or, with an ACTA0105, not a kebab name.</summary>
    private static string? ReadKebabName(
        KeyValuePair<string, TypedConstant> named,
        string requirement,
        List<DiagnosticRecord> diagnostics,
        Location location
    )
    {
        if (NonBlank(named) is not { } name)
        {
            return null;
        }

        if (KebabName.IsValid(name, maxLength: 128, allowSystemPrefix: false))
        {
            return name;
        }

        diagnostics.Add(ManifestDiagnostics.InvalidPolicyValue(named.Key, $"\"{name}\"", requirement, location));
        return null;
    }

    /// <summary>The argument's text, or null when it is not a string or is blank.</summary>
    private static string? NonBlank(KeyValuePair<string, TypedConstant> named) =>
        named.Value.Value is string text && !string.IsNullOrWhiteSpace(text) ? text : null;
}
