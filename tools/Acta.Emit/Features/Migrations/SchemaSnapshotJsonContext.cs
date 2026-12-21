using System.Text.Json.Serialization;

namespace Acta.Emit.Features.Migrations;

/// <summary>
/// Serializer for the committed snapshot and the released contract. Only the roots are declared: the generator walks
/// the whole record graph from each, so the nested records need no attribute of their own. A null is not written, so a
/// table with no options carries no Options line.
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ReleasedContract))]
[JsonSerializable(typeof(SchemaSnapshot))]
internal sealed partial class SchemaSnapshotJsonContext : JsonSerializerContext;
