using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using static Acta.Generators.ActaManifestGenerator;

namespace Acta.Generators;

internal sealed record DiscoveredJob(
    string JobName,
    INamedTypeSymbol? HandlerType,
    DeclaredNamespace? ClassNamespace,
    string MethodName,
    string DurableNamesMember,
    bool IsStaticMethod,
    ITypeSymbol? InputType,
    ImmutableArray<IParameterSymbol> InputParameters,
    ITypeSymbol? ResultType,
    string InputPayloadFormatName,
    string? ResultPayloadFormatName,
    JobInvocationKind InvocationKind,
    bool RequiresJobContext,
    bool RequiresCancellationToken,
    string PriorityName,
    int MaxAttempts,
    int? ConcurrencyLimit,
    string? RateLimit,
    string? RateName,
    string? Lane,
    string EventRecordingName,
    // This and StatesJobRetention: whether the [Job] names the argument, whatever its value, which EventRecordingName
    // cannot tell once it folds an omitted one into the default.
    bool StatesEventRecording,
    string AlertProfileName,
    string FiringFailurePolicyName,
    string ScheduledDeliveryName,
    byte TenantRequirementId,
    string? InputTemplateJson,
    string? Backoff,
    int? ExecutionTimeoutSeconds,
    int? DeadlineSeconds,
    byte DeadlineBehaviorId,
    int? JobRetentionSeconds,
    bool StatesJobRetention,
    string? AlertChannelName,
    string? RunbookUrl,
    string? DisplayName,
    string? Description,
    bool CanCreateDefaultInput,
    ImmutableArray<DiscoveredSchedule> Schedules,
    Location Location,
    ImmutableArray<DiagnosticRecord> Diagnostics
)
{
    /// <summary>
    /// Several input parameters: the job's input is a generated argument record of them, named at emit.
    /// </summary>
    public bool TakesArguments => InputParameters.Length > 1;

    /// <summary>The global-qualified name of the generated argument record, set at emit when <see cref="TakesArguments"/>.</summary>
    public string? ArgumentsTypeName { get; init; }

    /// <summary>
    /// The suffix of this job's dispatch members. The job's index in the sorted job array keeps
    /// apart names that map to one identifier, such as `send.mail` and `send-mail`.
    /// </summary>
    public string DispatchSuffix(int index) => $"{index}_{GeneratorText.Sanitize(JobName)}";
}
