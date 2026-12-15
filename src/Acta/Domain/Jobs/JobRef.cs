using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Acta;

/// <summary>
/// A job's public reference: job_ followed by the 32 lowercase hex digits of a UUID, such as job_01a14f4e954e7bf68ac609f3fcad8e3d.
/// A named ledger hands out its address, which adds @ and its name (@eu). Every API addresses a job by it and refuses one
/// addressed to another ledger: over HTTP, a 400 with reasonCode ledger-mismatch. A bare ref copies and searches as one word;
/// refs read in creation order.
/// </summary>
/// <remarks>The numeric job id stays the engine's internal identity.</remarks>
[JsonConverter(typeof(JobRefJsonConverter))]
public readonly record struct JobRef(Guid Value, string? Ledger = null) : IEntityRef
{
    public const string Prefix = "job_";

    /// <summary>
    /// The ledger the ref is addressed to, or null for a bare ref: the ledger's name, lowercase. The constructor throws
    /// <see cref="ArgumentException"/> for any other text. Equality compares <see cref="Value"/> regardless of ledger
    /// address, while <see cref="Ledger"/> and <see cref="ToString"/> preserve the address. A lookup by a ref
    /// addressed to another ledger throws <see cref="LedgerMismatchException"/>.
    /// </summary>
    public string? Ledger { get; } = EntityRefCodec.Ledger(Ledger);

    /// <summary>The same job's ref with no address.</summary>
    public JobRef Bare => new(Value);

    /// <summary>
    /// Allocate a fresh ref as a UUIDv7. The enqueue and permanent-job operations call this to mint
    /// each job's ref in C# and pass it into the inserting routine; the database never defaults it.
    /// </summary>
    public static JobRef New() => new(Guid.CreateVersion7());

    public override string ToString() => EntityRefCodec.Render(Prefix, Value, Ledger);

    /// <summary>Two refs are equal when they identify the same job regardless of ledger address.</summary>
    public bool Equals(JobRef other) => Value == other.Value;

    /// <inheritdoc/>
    public override int GetHashCode() => Value.GetHashCode();

    /// <summary>
    /// The ref as its Guid, for a column of your own, a message, or a call that cannot carry <see cref="JobRef"/>;
    /// the Guid converts to a <see cref="JobLookup"/>, so it passes back to every <see cref="IJobs"/> call.
    /// </summary>
    public static explicit operator Guid(JobRef jobRef) => jobRef.Value;

    /// <summary>
    /// Parse a job ref, throwing <see cref="FormatException"/> on malformed input.
    /// </summary>
    public static JobRef Parse(string value) =>
        TryParse(value, out var jobRef) ? jobRef : throw new FormatException($"'{value}' is not a valid job ref.");

    /// <summary>
    /// Parse a job ref: <c>job_</c> exactly, then 32 hex digits in any casing, then nothing or <c>@</c> and a ledger's
    /// name. Rejects every other value, another entity's prefix, the dashed Guid, and the bare Guid included.
    /// </summary>
    public static bool TryParse(string? value, out JobRef jobRef)
    {
        if (EntityRefCodec.TryParse(Prefix, value, out var parsed, out var ledger))
        {
            jobRef = new JobRef(parsed, ledger);
            return true;
        }

        jobRef = default;
        return false;
    }
}
