using System.Text.Json.Serialization;

namespace Acta;

/// <summary>
/// A ledger's public reference: ldg_ followed by the 32 lowercase hex digits of a UUID, such as ldg_01a14f4d7b2a7c4f8e1d3b5a6c7e9f01.
/// A database's first deploy gives it one, and it keeps it.
/// </summary>
/// <remarks>The numeric ledger id stays the engine's internal identity; the highest one is the database's ledger.</remarks>
[JsonConverter(typeof(LedgerRefJsonConverter))]
public readonly record struct LedgerRef(Guid Value)
{
    public const string Prefix = "ldg_";

    /// <summary>
    /// Allocate a fresh ref as a UUIDv7. A deploy mints the ref in C# and passes it into the inserting statement; the
    /// database never defaults it.
    /// </summary>
    public static LedgerRef New() => new(Guid.CreateVersion7());

    public override string ToString() => EntityRefCodec.Render(Prefix, Value);

    /// <summary>
    /// Parse a ledger ref, throwing <see cref="FormatException"/> on malformed input.
    /// </summary>
    public static LedgerRef Parse(string value) =>
        TryParse(value, out var ledgerRef) ? ledgerRef : throw new FormatException($"'{value}' is not a valid ledger ref.");

    /// <summary>
    /// Parse a ledger ref: <c>ldg_</c> exactly, then 32 hex digits in any casing. Rejects every other value,
    /// another entity's prefix, the dashed Guid, and the bare Guid included.
    /// </summary>
    public static bool TryParse(string? value, out LedgerRef ledgerRef)
    {
        if (EntityRefCodec.TryParse(Prefix, value, out var parsed))
        {
            ledgerRef = new LedgerRef(parsed);
            return true;
        }

        ledgerRef = default;
        return false;
    }
}
