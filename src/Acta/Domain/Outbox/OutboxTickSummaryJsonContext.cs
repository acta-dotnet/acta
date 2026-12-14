using System.Text.Json.Serialization;

namespace Acta;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(OutboxTickSummary))]
internal sealed partial class OutboxTickSummaryJsonContext : JsonSerializerContext;
