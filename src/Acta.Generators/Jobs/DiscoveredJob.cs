using Microsoft.CodeAnalysis;
using static Acta.Generators.ActaManifestGenerator;

namespace Acta.Generators;

/// <summary>
/// A <c>[Job]</c> handler as the pipeline caches it, so a type is held as its name: a symbol is equal only within one
/// compilation, and keeps that compilation in memory. A <c>Display</c> name is global-qualified, as generated source writes
/// the type, and a <c>Readable</c> one is for a message.
/// </summary>
internal sealed record DiscoveredJob(
    string JobName,
    string HandlerTypeDisplay,
    string HandlerTypeReadable,
    string? HandlerDisposeStatement,
    DeclaredNamespace? ClassNamespace,
    string MethodName,
    string DurableNamesMember,
    bool IsStaticMethod,
    string? InputTypeDisplay,
    string? InputTypeReadable,
    EquatableArray<JobParameter> InputParameters,
    string? ResultTypeDisplay,
    string ContractAccessibility,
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
    // This and StatesRetention: whether the [Job] names the argument, whatever its value, which EventRecordingName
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
    int? RetentionSeconds,
    bool StatesRetention,
    string? AlertChannelName,
    string? RunbookUrl,
    string? DisplayName,
    string? Description,
    bool CanCreateDefaultInput,
    EquatableArray<DiscoveredSchedule> Schedules,
    // Not a LocationInfo: a #pragma silences only a diagnostic located in a syntax tree.
    Location Location,
    EquatableArray<DiagnosticRecord> Diagnostics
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
