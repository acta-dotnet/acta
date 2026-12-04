using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Xunit;

namespace Acta.Tests.Wire;

/// <summary>
/// The form of the JSON Acta stores: compact, with only the escapes JSON asks for, and the same bytes from every way of
/// writing one value, since a repeated signal raise compares them.
/// </summary>
public sealed partial class StoredJsonTests
{
    // Letters outside ASCII, the characters the default encoder escapes for HTML, a quote, a backslash and a line break.
    private static readonly Note Sample = new("Vončina's <b> 1+1 & ž \"q\" \\ \n", "Etc/GMT+5");

    private const string Stored = """{"text":"Vončina's <b> 1+1 & ž \"q\" \\ \n","zone":"Etc/GMT+5"}""";

    [Fact]
    public void Every_way_of_writing_a_value_stores_the_same_bytes()
    {
        var plain = new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        var escapedAndIndented = new JsonSerializerOptions(plain) { Encoder = JavaScriptEncoder.Default, WriteIndented = true };
        JobPayload[] written =
        [
            JobPayload.Json(Sample),
            JobPayload.Json(Sample, NoteContext.Default.Note),
            JsonJobPayloadSerializer.WithResolver(NoteContext.Default).Serialize(Sample),
            new JsonJobPayloadSerializer(plain).Serialize(Sample),
            new JsonJobPayloadSerializer(escapedAndIndented).Serialize(Sample),
        ];

        Assert.All(written, payload => Assert.Equal(Stored, Encoding.UTF8.GetString(payload.Data.Span)));
        Assert.Equal(Sample, JsonJobPayloadSerializer.Default.Deserialize<Note>(written[0]));
    }

    /// <summary>
    /// What the encoder still escapes freezes with the stored form: a character outside the basic plane, written as its
    /// surrogate pair, and the two separators JavaScript reads as line breaks.
    /// </summary>
    [Fact]
    public void A_character_outside_the_basic_plane_and_a_line_separator_are_escaped()
    {
        Assert.Equal(
            """
            "\uD83D\uDE00 \u2028 \u2029 é 日本"
            """,
            Encoding.UTF8.GetString(JobPayload.Json("\U0001F600 \u2028 \u2029 é 日本").Data.Span)
        );
    }

    /// <summary>
    /// A property's name and an enum's are escaped by the options' own metadata, before any writer sees them, and are
    /// stored as text all the same.
    /// </summary>
    [Fact]
    public void A_name_the_options_escaped_is_stored_as_text()
    {
        var order = new Naročilo("Vončina", Vrsta.Običajno);

        Assert.Equal(
            """{"naročnik":"Vončina","vrsta":"Običajno"}""",
            Encoding.UTF8.GetString(JobPayload.Json(order, NoteContext.Default.Naročilo).Data.Span)
        );
    }

    [Fact]
    public void An_application_serializers_depth_limit_holds_whatever_its_indentation()
    {
        var nested = JsonDocument.Parse("[[1]]").RootElement;
        var shallow = new JsonSerializerOptions { MaxDepth = 1, TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        var indented = new JsonSerializerOptions(shallow) { WriteIndented = true };

        Assert.Throws<JsonException>(() => new JsonJobPayloadSerializer(shallow).Serialize(nested));
        Assert.Throws<JsonException>(() => new JsonJobPayloadSerializer(indented).Serialize(nested));

        var atTheLimit = new JsonJobPayloadSerializer(new JsonSerializerOptions(indented) { MaxDepth = 2 });
        Assert.Equal("[[1]]", Encoding.UTF8.GetString(atTheLimit.Serialize(nested).Data.Span));
    }

    [Fact]
    public void A_firing_envelope_keeps_a_zone_with_a_plus_and_stays_ascii()
    {
        var at = new DateTime(2026, 5, 4, 3, 0, 0, DateTimeKind.Utc);
        var json = new FiringEnvelope(
            Guid.Empty,
            FiringEnvelope.ScheduledKind,
            at,
            [new TriggeringSchedule("nightly", at, "Etc/GMT+5", at)]
        ).ToJson();

        Assert.Contains("\"timeZoneId\":\"Etc/GMT+5\"", json, StringComparison.Ordinal);
        Assert.True(Ascii.IsValid(json));
    }

    [Fact]
    public void Outbox_tags_are_written_as_text()
    {
        Assert.Equal(
            """{"tags":[{"name":"customer","value":"Vončina's"}]}""",
            OutboxMetaWriter.Write([new TagInput("customer", "Vončina's")])
        );
    }

    public sealed record Note(string Text, string Zone);

    public sealed record Naročilo(string Naročnik, Vrsta Vrsta);

    public enum Vrsta
    {
        Nujno,
        Običajno,
    }

    [JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UseStringEnumConverter = true)]
    [JsonSerializable(typeof(Note))]
    [JsonSerializable(typeof(Naročilo))]
    private sealed partial class NoteContext : JsonSerializerContext;
}
