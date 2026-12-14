using System.Text.Json.Serialization;

namespace Acta;

/// <summary>
/// The <c>sys.alerts</c> projection cursor as one value: the <c>created_at_utc</c>, the execution number and the id of
/// the last event consumed, or the horizon an empty read advanced the instant to, at execution 0. One variable holds all
/// three so a checkpoint is one write and two writers can never interleave the parts of different checkpoints.
/// </summary>
internal sealed record AlertsCursor(
    [property: JsonConverter(typeof(UtcInstantJsonConverter))] DateTime CreatedAtUtc,
    long ExecutionNumber,
    long EventId
)
{
    /// <summary>The variable on the namespace's <c>sys.alerts</c> slot that holds the cursor.</summary>
    public const string VariableName = "alerts-cursor";
}
