using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Acta;

/// <summary>
/// The form of the JSON Acta stores: compact, with only the escapes JSON itself asks for, so stored text reads as it
/// was written and costs its UTF-8 bytes. The bytes go into a database column, never into HTML. Every writer of a
/// stored value that can hold text in C# writes through here, because the bytes are compared: a repeated signal raise
/// is the same raise only when its value's bytes equal the stored ones. A value a routine builds in SQL is JSON as its
/// database writes it.
/// </summary>
internal static class StoredJson
{
    public static readonly JavaScriptEncoder Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;

    public static readonly JsonWriterOptions WriterOptions = new() { Encoder = Encoder };

    // Cached compact, relaxed-encoder clones of caller options so custom JsonSerializerContexts canonicalize in a
    // single serialization pass instead of serializing, reparsing a JsonDocument, and rewriting every token.
    private static readonly ConditionalWeakTable<JsonSerializerOptions, JsonSerializerOptions> RelaxedClones = new();

    /// <summary>
    /// <paramref name="value"/> as stored bytes. The escaping and the missing indentation are this form's, whatever the
    /// options behind <paramref name="typeInfo"/> say; everything else is those options', their depth limit included.
    /// </summary>
    public static byte[] Write<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        var options = typeInfo.Options;
        if (ReferenceEquals(options.Encoder, Encoder) && !options.WriteIndented)
        {
            return JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        }

        if (options.TypeInfoResolver is not null)
        {
            var relaxed = RelaxedClones.GetValue(options, CreateRelaxedClone);
            if (relaxed.TryGetTypeInfo(typeof(T), out var relaxedInfo) && relaxedInfo is JsonTypeInfo<T> typedInfo)
            {
                return JsonSerializer.SerializeToUtf8Bytes(value, typedInfo);
            }
        }

        // Fallback for detached JsonTypeInfo instances whose options carry no resolver: rewrite token by token so
        // property names and enums match the canonical stored form.
        var written = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        using var document = JsonDocument.Parse(written, new JsonDocumentOptions { MaxDepth = options.MaxDepth });
        var buffer = new ArrayBufferWriter<byte>(written.Length);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions with { MaxDepth = options.MaxDepth }))
        {
            document.RootElement.WriteTo(writer);
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static JsonSerializerOptions CreateRelaxedClone(JsonSerializerOptions source)
    {
        var clone = new JsonSerializerOptions(source) { Encoder = Encoder, WriteIndented = false };
        clone.MakeReadOnly();
        return clone;
    }
}
