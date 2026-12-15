using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Acta;

/// <summary>
/// A worker's public reference: wrk_ followed by the 32 lowercase hex digits of a UUID, such as wrk_01a14f4d7b2a7c4f8e1d3b5a6c7e9f01.
/// A named ledger hands out its address, which adds @ and its name, such as @eu. Every API refuses one addressed to another
/// ledger: over HTTP, a 400 with reasonCode ledger-mismatch. Each start of a worker process gets a new one.
/// </summary>
/// <remarks>The numeric worker id stays the engine's internal identity; a worker row is never reused.</remarks>
[JsonConverter(typeof(WorkerRefJsonConverter))]
public readonly record struct WorkerRef(Guid Value, string? Ledger = null) : IEntityRef
{
    public const string Prefix = "wrk_";

    /// <inheritdoc cref="JobRef.Ledger"/>
    public string? Ledger { get; } = EntityRefCodec.Ledger(Ledger);

    /// <summary>The same worker's ref with no address.</summary>
    public WorkerRef Bare => new(Value);

    /// <summary>
    /// Allocate a fresh ref as a UUIDv7. Worker registration mints the ref in C# and passes it
    /// into the inserting routine; the database never defaults it.
    /// </summary>
    public static WorkerRef New() => new(Guid.CreateVersion7());

    public override string ToString() => EntityRefCodec.Render(Prefix, Value, Ledger);

    /// <summary>Two refs are equal when they identify the same worker regardless of ledger address.</summary>
    public bool Equals(WorkerRef other) => Value == other.Value;

    /// <inheritdoc/>
    public override int GetHashCode() => Value.GetHashCode();

    /// <summary>
    /// Parse a worker ref, throwing <see cref="FormatException"/> on malformed input.
    /// </summary>
    public static WorkerRef Parse(string value) =>
        TryParse(value, out var workerRef) ? workerRef : throw new FormatException($"'{value}' is not a valid worker ref.");

    /// <summary>
    /// Parse a worker ref: <c>wrk_</c> exactly, then 32 hex digits in any casing, then nothing or <c>@</c> and a ledger's
    /// name. Rejects every other value, another entity's prefix, the dashed Guid, and the bare Guid included.
    /// </summary>
    public static bool TryParse(string? value, out WorkerRef workerRef)
    {
        if (EntityRefCodec.TryParse(Prefix, value, out var parsed, out var ledger))
        {
            workerRef = new WorkerRef(parsed, ledger);
            return true;
        }

        workerRef = default;
        return false;
    }
}
