using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Acta;

/// <summary>
/// Built-in <see cref="IJobPayloadSerializer"/> for <see cref="JobPayloadFormat.Json"/>: <see cref="System.Text.Json.JsonSerializer"/>
/// with the framework's <see cref="DefaultJsonOptions"/>, which are Web defaults (camelCase property names, case-insensitive reads),
/// enums as camelCase strings, strict JSON on input, numbers readable from JSON strings. An app that needs other behavior passes its
/// own <see cref="JsonSerializerOptions"/> to the constructor or registers another <see cref="IJobPayloadSerializer"/> for the
/// <c>json</c> format id. A payload is stored compact, with only the escapes JSON asks for: the options'
/// <see cref="JsonSerializerOptions.Encoder"/> and <see cref="JsonSerializerOptions.WriteIndented"/> do not apply to it.
/// </summary>
public sealed class JsonJobPayloadSerializer(JsonSerializerOptions options) : IJobPayloadSerializer
{
    /// <summary>
    /// Framework defaults: the <see cref="JsonSerializerDefaults.Web"/> baseline (camelCase names plus
    /// <see cref="JsonNumberHandling.AllowReadingFromString"/>); reads are case-insensitive for property names and enum strings; enums
    /// emit as camelCase strings but tolerate numbers; input is strict JSON, the rule <see cref="JobPayload.FromBytes(JobPayloadFormat, byte[])"/> enforces.
    /// <see cref="JsonSerializerOptions.DefaultIgnoreCondition"/> is pinned to <see cref="JsonIgnoreCondition.Never"/> so nulls and
    /// defaults round-trip, letting the receiver tell a null field from an omitted one. A <see cref="JobRef"/>, <see cref="WorkerRef"/>
    /// or <see cref="AlertRef"/> is written bare and read in either form, so a typed ref in a stored payload carries no address.
    /// </summary>
    public static JsonSerializerOptions DefaultJsonOptions { get; } = BuildDefaults(resolver: null);

    /// <summary>
    /// Shared instance using <see cref="DefaultJsonOptions"/>, reused by <see cref="JobPayload.Json{T}(T)"/>
    /// so callers that don't need custom options don't allocate a fresh serializer per call.
    /// </summary>
    public static JsonJobPayloadSerializer Default { get; } = new();

    private readonly JsonSerializerOptions _options = options ?? throw new ArgumentNullException(nameof(options));

    /// <summary>The options every payload's metadata resolves from, which a reflection-off start asks for each job type.</summary>
    internal JsonSerializerOptions Options => _options;

    public JsonJobPayloadSerializer()
        : this(DefaultJsonOptions) { }

    /// <summary>
    /// Builds a serializer whose options resolve payload type metadata from <paramref name="resolver"/>
    /// (an app-supplied source-generated <c>JsonSerializerContext</c>), so payload (de)serialization needs
    /// no reflection under Native AOT. Wire it via <c>IActaBuilder.UseJsonPayloads(...)</c>. The framework
    /// wire shape (camelCase, string enums) still applies; the resolver supplies only the type metadata, which a
    /// context generated for serialization alone lacks.
    /// </summary>
    public static JsonJobPayloadSerializer WithResolver(IJsonTypeInfoResolver resolver) =>
        new(BuildDefaults(resolver ?? throw new ArgumentNullException(nameof(resolver))));

    /// <summary>
    /// The reflection members below (string-enum converter, DefaultJsonTypeInfoResolver) run only
    /// inside the IsReflectionEnabledByDefault branch - never under reflection-off Native AOT,
    /// where the branch is dead and trimmed. The analyzer can't evaluate the feature switch, so
    /// suppress here; the guarantee is the feature guard, not these attributes.
    /// </summary>
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2026",
        Justification = "Reflection JSON path is guarded by JsonSerializer.IsReflectionEnabledByDefault; unreachable under reflection-off AOT."
    )]
    [UnconditionalSuppressMessage(
        "AOT",
        "IL3050",
        Justification = "Reflection JSON path is guarded by JsonSerializer.IsReflectionEnabledByDefault; unreachable under reflection-off AOT."
    )]
    private static JsonSerializerOptions BuildDefaults(IJsonTypeInfoResolver? resolver)
    {
        var options = Shape();
        // Read the feature switch DIRECTLY in the condition (not via a local): the trim/AOT analyzers
        // only recognize the reflection branch as guarded - and so stay silent about the reflection-only
        // members inside it - when JsonSerializer.IsReflectionEnabledByDefault is the if-condition itself.
        if (JsonSerializer.IsReflectionEnabledByDefault)
        {
            // The non-generic JsonStringEnumConverter builds per-enum converters by reflection; only safe
            // on the reflection path. Under reflection-off the app's source-generated context
            // (UseStringEnumConverter) supplies the AOT-safe string-enum metadata.
            options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: true));
            // Chain the reflection default so unlisted types still round-trip; an app resolver, when
            // supplied, takes precedence.
            options.TypeInfoResolver = resolver is null
                ? JsonTypeInfoResolver.Combine(GeneratedJsonMetadata.Resolver, new DefaultJsonTypeInfoResolver())
                : JsonTypeInfoResolver.Combine(resolver, GeneratedJsonMetadata.Resolver, new DefaultJsonTypeInfoResolver());
        }
        else
        {
            options.TypeInfoResolver = ReflectionFreeResolver(resolver);
        }
        options.MakeReadOnly();
        return options;
    }

    /// <summary>
    /// The options every mode starts from, before its resolver. A ref's converter here outranks the one its type names,
    /// under a source-generated context too.
    /// </summary>
    internal static JsonSerializerOptions Shape() =>
        new(JsonSerializerDefaults.Web)
        {
            // Pinned (already set by Web defaults, kept explicit so a runtime-upgrade change to
            // JsonSerializerDefaults can't silently flip our wire shape, and so consumers copying
            // these options into a different baseline see what we depend on).
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            // The stored form's, so a property's name is written as its value is.
            Encoder = StoredJson.Encoder,
            Converters =
            {
                new JsonStringEnumConverter<EnqueueJobAction>(JsonNamingPolicy.CamelCase),
                new BareRefJsonConverter<JobRef>(new JobRefJsonConverter(), r => r.Bare),
                new BareRefJsonConverter<WorkerRef>(new WorkerRefJsonConverter(), r => r.Bare),
                new BareRefJsonConverter<AlertRef>(new AlertRefJsonConverter(), r => r.Bare),
            },
        };

    /// <summary>
    /// The resolver a reflection-off (Native AOT) build reads metadata from: the app-supplied resolver first, then
    /// <see cref="ActaSystemJobJsonContext"/>, so a value Acta persists itself never depends on the app registering
    /// its type. Without an app resolver the framework context stands alone, so MakeReadOnly never installs the
    /// reflection resolver, which throws under reflection-off, and an unlisted type fails with a "no metadata" error.
    /// </summary>
    internal static IJsonTypeInfoResolver ReflectionFreeResolver(IJsonTypeInfoResolver? resolver) =>
        resolver is null
            ? JsonTypeInfoResolver.Combine(GeneratedJsonMetadata.Resolver, ActaSystemJobJsonContext.Default)
            : JsonTypeInfoResolver.Combine(resolver, GeneratedJsonMetadata.Resolver, ActaSystemJobJsonContext.Default);

    public JobPayloadFormat Format => JobPayloadFormat.Json;

    /// <summary>
    /// Resolves T's metadata from the configured options and uses the JsonTypeInfo&lt;T&gt;
    /// overloads, which are free of the reflection Requires* attributes the generic
    /// JsonSerializer.Serialize/Deserialize overloads carry. Under reflection-on the default
    /// resolver supplies the metadata; under reflection-off the app-supplied source-generated
    /// resolver does. An unresolved T throws a clear "no metadata" error.
    /// </summary>
    public JobPayload Serialize<T>(T value)
    {
        var typeInfo = (JsonTypeInfo<T>)_options.GetTypeInfo(typeof(T));
        return JobPayload.Trusted(Format, StoredJson.Write(value, typeInfo));
    }

    public T Deserialize<T>(JobPayload payload)
    {
        if (payload.Format.Id != Format.Id)
        {
            throw new InvalidOperationException($"JsonJobPayloadSerializer cannot deserialize payload format '{payload.Format}'.");
        }

        var typeInfo = (JsonTypeInfo<T>)_options.GetTypeInfo(typeof(T));
        return JsonSerializer.Deserialize(payload.Data.Span, typeInfo)
            ?? throw new InvalidOperationException("JSON payload deserialized to null.");
    }
}

internal sealed class BareRefJsonConverter<TRef>(JsonConverter<TRef> printed, Func<TRef, TRef> bare) : JsonConverter<TRef>
    where TRef : struct
{
    public override TRef Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        printed.Read(ref reader, typeToConvert, options);

    public override void Write(Utf8JsonWriter writer, TRef value, JsonSerializerOptions options) =>
        printed.Write(writer, bare(value), options);
}

/// <summary>
/// Source-generated metadata for every value Acta persists itself through <see cref="JsonJobPayloadSerializer.Default"/> (the
/// <c>sys.alerts</c> cursor, its poison records, the <c>sys.retention</c> cursor, a bounded group wait's deadline)
/// and for the standard scalars and Acta's refs, so a reflection-off app needs no registration for a scalar input, result,
/// variable, or schedule seed. A reflection-off build chains it after the app's resolver
/// (<see cref="JsonJobPayloadSerializer.ReflectionFreeResolver"/>).
/// </summary>
[JsonSerializable(typeof(AlertRef))]
[JsonSerializable(typeof(AlertsCursor))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(byte))]
[JsonSerializable(typeof(char))]
[JsonSerializable(typeof(DateOnly))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(EnqueueJobResponse))]
[JsonSerializable(typeof(EnqueueJobsResponse))]
[JsonSerializable(typeof(float))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(JobRef))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(RetentionCursor))]
[JsonSerializable(typeof(sbyte))]
[JsonSerializable(typeof(short))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(TimeOnly))]
[JsonSerializable(typeof(TimeSpan))]
[JsonSerializable(typeof(uint))]
[JsonSerializable(typeof(ulong))]
[JsonSerializable(typeof(ushort))]
[JsonSerializable(typeof(WorkerRef))]
internal sealed partial class ActaSystemJobJsonContext : JsonSerializerContext;
