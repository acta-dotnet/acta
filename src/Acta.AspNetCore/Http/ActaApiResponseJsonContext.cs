using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Acta.AspNetCore;

/// <summary>
/// Source-generated fast-path JSON serializer for every response type written by the API. Uses
/// <see cref="JsonSourceGenerationMode.Serialization"/> so response types emit direct UTF-8 writers without
/// unused deserialization metadata, while <see cref="RelaxedWriterOptions"/> applies relaxed JSON escaping
/// on the <see cref="Utf8JsonWriter"/> directly.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    GenerationMode = JsonSourceGenerationMode.Serialization
)]
[JsonSerializable(typeof(AcknowledgeAlertResponse))]
[JsonSerializable(typeof(ArchiveCalendarResponse))]
[JsonSerializable(typeof(CancelJobResponse))]
[JsonSerializable(typeof(ClearJobSignalResponse))]
[JsonSerializable(typeof(DiscardOutboxResponse))]
[JsonSerializable(typeof(EnqueueJobResponse))]
[JsonSerializable(typeof(EnqueueJobsResponse))]
[JsonSerializable(typeof(ExplainJobResponse))]
[JsonSerializable(typeof(GetAlertResponse))]
[JsonSerializable(typeof(GetCalendarDetailResponse))]
[JsonSerializable(typeof(GetCalendarResponse), GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(GetCapabilitiesResponse))]
[JsonSerializable(typeof(GetDefinitionInputTemplateResponse))]
[JsonSerializable(typeof(GetDefinitionPerformanceResponse))]
[JsonSerializable(typeof(GetDefinitionResponse))]
[JsonSerializable(typeof(GetJobDetailResponse))]
[JsonSerializable(typeof(GetJobLineageMapResponse))]
[JsonSerializable(typeof(GetJobResponse))]
[JsonSerializable(typeof(GetJobStatusResponse))]
[JsonSerializable(typeof(GetNamespaceResponse))]
[JsonSerializable(typeof(GetOverviewResponse))]
[JsonSerializable(typeof(GetScheduleResponse))]
[JsonSerializable(typeof(GetTenantResponse))]
[JsonSerializable(typeof(GetWorkerResponse))]
[JsonSerializable(typeof(ListAlertsResponse))]
[JsonSerializable(typeof(ListCalendarDependentsResponse))]
[JsonSerializable(typeof(ListCalendarsResponse))]
[JsonSerializable(typeof(ListCalendarVersionsResponse))]
[JsonSerializable(typeof(ListDefinitionsResponse))]
[JsonSerializable(typeof(ListEventsItem), GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(ListEventsResponse))]
[JsonSerializable(typeof(ListJobCheckpointsResponse))]
[JsonSerializable(typeof(ListJobsResponse))]
[JsonSerializable(typeof(ListJobStepsResponse))]
[JsonSerializable(typeof(ListLedgersResponse))]
[JsonSerializable(typeof(ListNamespacesResponse))]
[JsonSerializable(typeof(ListOutboxSourcesResponse))]
[JsonSerializable(typeof(ListQuarantinedOutboxResponse))]
[JsonSerializable(typeof(ListSchedulesResponse))]
[JsonSerializable(typeof(ListTagsResponse))]
[JsonSerializable(typeof(ListTenantsResponse))]
[JsonSerializable(typeof(ListWorkersResponse))]
[JsonSerializable(typeof(PauseJobResponse))]
[JsonSerializable(typeof(PauseScheduleResponse))]
[JsonSerializable(typeof(PreviewCalendarResponse))]
[JsonSerializable(typeof(PreviewScheduleResponse))]
[JsonSerializable(typeof(PublishCalendarResponse))]
[JsonSerializable(typeof(RaiseJobSignalResponse))]
[JsonSerializable(typeof(RegisterTenantResponse))]
[JsonSerializable(typeof(RemoveScheduleResponse))]
[JsonSerializable(typeof(RemoveTagResponse))]
[JsonSerializable(typeof(ReprioritizeJobResponse))]
[JsonSerializable(typeof(RequeueOutboxResponse))]
[JsonSerializable(typeof(RescheduleJobResponse))]
[JsonSerializable(typeof(ResolveAlertResponse))]
[JsonSerializable(typeof(RestartJobResponse))]
[JsonSerializable(typeof(ResumeJobResponse))]
[JsonSerializable(typeof(ResumeNamespaceResponse))]
[JsonSerializable(typeof(ResumeScheduleResponse))]
[JsonSerializable(typeof(ResumeTenantResponse))]
[JsonSerializable(typeof(RetireDefinitionResponse))]
[JsonSerializable(typeof(SaveCalendarDraftResponse))]
[JsonSerializable(typeof(SuspendNamespaceResponse))]
[JsonSerializable(typeof(SuspendTenantResponse))]
[JsonSerializable(typeof(TriggerScheduleResponse))]
[JsonSerializable(typeof(UpdateDefinitionOverridesResponse))]
[JsonSerializable(typeof(UpdateJobInputResponse))]
[JsonSerializable(typeof(UpdateNamespaceResponse))]
[JsonSerializable(typeof(UpdateTenantResponse))]
[JsonSerializable(typeof(UpsertScheduleResponse))]
[JsonSerializable(typeof(UpsertTagResponse))]
internal sealed partial class ActaApiResponseJsonContext : JsonSerializerContext
{
    /// <summary>
    /// Writer options that escape only what JSON requires, applied directly on <see cref="Utf8JsonWriter"/> so
    /// the source-generated fast-path <c>SerializeHandler</c> runs without metadata fallback.
    /// </summary>
    internal static readonly JsonWriterOptions RelaxedWriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// The response context whose <c>JsonTypeInfo</c> entries carry the source-generated fast-path writers.
    /// Always pass to <see cref="RouteTable.Json{T}"/> or <see cref="Serialize{T}"/> so relaxed escaping applies.
    /// </summary>
    internal static ActaApiResponseJsonContext Relaxed => Default;

    /// <summary>Serializes <paramref name="value"/> using <paramref name="typeInfo"/> with relaxed JSON escaping.</summary>
    internal static string Serialize<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer, RelaxedWriterOptions))
        {
            JsonSerializer.Serialize(writer, value, typeInfo);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
