using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Acta;

/// <summary>
/// The form of the JSON Acta stores: compact, with only the escapes JSON itself asks for, so stored text reads as it
/// was written and costs its UTF-8 bytes. The bytes go into a database column, never into HTML. Every writer of a
/// stored value that can hold text writes through here, because the bytes are compared: a repeated signal raise is the
/// same raise only when its value's bytes equal the stored ones.
/// </summary>
internal static class StoredJson
{
    public static readonly JavaScriptEncoder Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;

    public static readonly JsonWriterOptions WriterOptions = new() { Encoder = Encoder };

    /// <summary>
    /// <paramref name="value"/> as stored bytes. The escaping and the missing indentation are this form's, whatever the
    /// options behind <paramref name="typeInfo"/> say; a property's name is written as those options encoded it.
    /// </summary>
    public static byte[] Write<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        // Options that already write this form take the serializer's pooled writer.
        if (ReferenceEquals(typeInfo.Options.Encoder, Encoder) && !typeInfo.Options.WriteIndented)
        {
            return JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            JsonSerializer.Serialize(writer, value, typeInfo);
        }

        return buffer.WrittenSpan.ToArray();
    }
}
