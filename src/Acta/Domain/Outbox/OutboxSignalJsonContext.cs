using System.Text.Json.Serialization;

namespace Acta;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(OutboxSignalPayload))]
internal sealed partial class OutboxSignalJsonContext : JsonSerializerContext;
