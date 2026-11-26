using System.Text.Json;
using System.Text.Json.Serialization;

namespace Acta;

/// <summary>
/// Serializes <see cref="LedgerRef"/> as its canonical lowercase string form.
/// </summary>
public sealed class LedgerRefJsonConverter : JsonConverter<LedgerRef>
{
    public override LedgerRef Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        LedgerRef.TryParse(reader.GetString(), out var ledgerRef) ? ledgerRef : throw new JsonException("Invalid ledger ref.");

    public override void Write(Utf8JsonWriter writer, LedgerRef value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}
