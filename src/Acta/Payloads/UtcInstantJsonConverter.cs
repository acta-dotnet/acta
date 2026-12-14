using System.Text.Json;
using System.Text.Json.Serialization;

namespace Acta;

/// <summary>
/// An instant in a value Acta stores for itself: written in UTC and read as UTC whatever offset the text carries, so
/// one an operator wrote by hand compares as the engine's own do.
/// </summary>
internal sealed class UtcInstantJsonConverter : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        DbParams.ToUtc(reader.GetDateTime());

    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) =>
        writer.WriteStringValue(DbParams.ToUtc(value));
}
