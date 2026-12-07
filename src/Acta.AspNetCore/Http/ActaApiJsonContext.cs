using System.Collections.Concurrent;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;

namespace Acta.AspNetCore;

/// <summary>
/// Source-generated JSON deserialization metadata for every request body type of the API, plus
/// <see cref="ProblemDetails"/> and <see cref="DateTime"/>. Response serialization lives in
/// <see cref="ActaApiResponseJsonContext"/> in serialization-only mode so unused response deserialization
/// metadata is omitted from the assembly. Unmapped request members fail the read so misspelled fields never vanish.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    GenerationMode = JsonSourceGenerationMode.Metadata
)]
[JsonSerializable(typeof(AcknowledgeAlertRequest))]
[JsonSerializable(typeof(ArchiveCalendarRequest))]
[JsonSerializable(typeof(CancelJobRequest))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(DiscardOutboxRequest))]
[JsonSerializable(typeof(EnqueueJobRequest))]
[JsonSerializable(typeof(EnqueueJobsRequest))]
[JsonSerializable(typeof(PauseJobRequest))]
[JsonSerializable(typeof(PauseScheduleRequest))]
[JsonSerializable(typeof(ProblemDetails))]
[JsonSerializable(typeof(PublishCalendarRequest))]
[JsonSerializable(typeof(RegisterTenantRequest))]
[JsonSerializable(typeof(ReprioritizeJobRequest))]
[JsonSerializable(typeof(RequeueOutboxRequest))]
[JsonSerializable(typeof(RescheduleJobRequest))]
[JsonSerializable(typeof(ResolveAlertRequest))]
[JsonSerializable(typeof(RestartJobRequest))]
[JsonSerializable(typeof(ResumeJobRequest))]
[JsonSerializable(typeof(ResumeNamespaceRequest))]
[JsonSerializable(typeof(ResumeScheduleRequest))]
[JsonSerializable(typeof(ResumeTenantRequest))]
[JsonSerializable(typeof(RetireDefinitionRequest))]
[JsonSerializable(typeof(SaveCalendarDraftRequest))]
[JsonSerializable(typeof(SuspendNamespaceRequest))]
[JsonSerializable(typeof(SuspendTenantRequest))]
[JsonSerializable(typeof(TriggerScheduleRequest))]
[JsonSerializable(typeof(UpdateDefinitionOverridesRequest))]
[JsonSerializable(typeof(UpdateJobInputRequest))]
[JsonSerializable(typeof(UpdateNamespaceRequest))]
[JsonSerializable(typeof(UpdateTenantRequest))]
[JsonSerializable(typeof(UpsertScheduleRequest))]
[JsonSerializable(typeof(UpsertTagRequest))]
internal sealed partial class ActaApiJsonContext : JsonSerializerContext
{
    // Built on first use, since the generated Default it copies is initialized in another part of this class.
    private static readonly Lazy<ActaApiJsonContext> RelaxedContext = new(CreateRelaxed);
    private static readonly ConcurrentDictionary<int, ActaApiJsonContext> ByEnvelopeDepth = new();

    /// <summary>
    /// The context the API reads and writes through: the generated options with the encoder that escapes only what JSON
    /// requires, as the CLI and the event details write. The generated Default keeps the default encoder, which writes an
    /// apostrophe and a plus sign as unicode escapes, and the attribute above cannot name an encoder.
    /// </summary>
    internal static ActaApiJsonContext Relaxed => RelaxedContext.Value;

    /// <summary>
    /// Returns a cached context allowing a payload nested up to <see cref="HttpBoundaryValidation.DefaultMaxJsonDepth"/>
    /// levels inside a request envelope of <paramref name="envelopeDepth"/> levels; the inner payload is then checked at
    /// exact depth <see cref="HttpBoundaryValidation.DefaultMaxJsonDepth"/>.
    /// </summary>
    internal static ActaApiJsonContext ForPayloadEnvelope(int envelopeDepth = 2) =>
        ByEnvelopeDepth.GetOrAdd(envelopeDepth, static depth => new ActaApiJsonContext(
            new JsonSerializerOptions(Default.Options)
            {
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                MaxDepth = HttpBoundaryValidation.DefaultMaxJsonDepth + depth,
            }
        ));

    private static ActaApiJsonContext CreateRelaxed() =>
        new(new JsonSerializerOptions(Default.Options) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
}
