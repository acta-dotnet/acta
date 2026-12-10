using System.Text;
using System.Text.Json;
using Xunit;

namespace Acta.Tests.Wire;

public class JobPayloadTests
{
    [Fact]
    public void None_HasNoneFormatAndEmptyBytes()
    {
        var payload = JobPayload.None;

        Assert.Equal(JobPayloadFormat.None, payload.Format);
        Assert.True(payload.Format.IsNone);
        Assert.True(payload.Data.IsEmpty);
        Assert.True(payload.IsNone);
        Assert.True(payload.IsEmpty);
    }

    [Fact]
    public void Default_EqualsNone()
    {
        var payload = default(JobPayload);

        Assert.Equal(JobPayloadFormat.None, payload.Format);
        Assert.True(payload.Data.IsEmpty);
        Assert.True(payload.IsNone);
    }

    [Fact]
    public void FromBytes_TakesOwnershipWithoutCopying()
    {
        var bytes = new byte[] { 1, 2, 3 };
        var payload = JobPayload.FromBytes(JobPayloadFormat.Bytes, bytes);

        bytes[0] = 9;

        Assert.Equal(9, payload.Data.Span[0]);
    }

    [Theory]
    [InlineData("{\"a\":1}")]
    [InlineData("42")]
    [InlineData("\"\"")]
    [InlineData("  [1, 2]  ")]
    [InlineData("null")]
    public void FromBytes_OneStrictJsonValue_IsAccepted(string json) =>
        Assert.Equal(JobPayloadFormat.Json, JobPayload.FromBytes(JobPayloadFormat.Json, Encoding.UTF8.GetBytes(json)).Format);

    // Public JobPayload leaves JSON nesting depth to the serializer; explicit edge caps (HTTP/outbox) pass maxDepth.
    [Fact]
    public void FromBytes_AllowsDeepJsonByDefaultAndExplicitMaxDepthEnforcesCeiling()
    {
        var depth64 = Encoding.UTF8.GetBytes(new string('[', 64) + new string(']', 64));
        var depth65 = Encoding.UTF8.GetBytes(new string('[', 65) + new string(']', 65));
        var depth100 = Encoding.UTF8.GetBytes(new string('[', 100) + new string(']', 100));

        // Public SDK accepts JSON nested deeper than 64 so apps with higher JsonSerializerOptions.MaxDepth are never blocked.
        Assert.Equal(JobPayloadFormat.Json, JobPayload.FromBytes(JobPayloadFormat.Json, depth64).Format);
        Assert.Equal(JobPayloadFormat.Json, JobPayload.FromBytes(JobPayloadFormat.Json, depth100).Format);
        Assert.Equal(JobPayloadFormat.Json, JobPayload.CopyBytes(JobPayloadFormat.Json, depth100).Format);

        // Internal bounded overloads used at ingress enforce the requested ceiling (floored at 64).
        Assert.Throws<ArgumentException>(() => JobPayload.FromBytes(JobPayloadFormat.Json, depth65, maxDepth: 64));
        Assert.Throws<ArgumentException>(() => JobPayload.CopyBytes(JobPayloadFormat.Json, depth65, maxDepth: 64));
        Assert.Equal(JobPayloadFormat.Json, JobPayload.FromBytes(JobPayloadFormat.Json, depth100, maxDepth: 128).Format);

        var deepRegistry = new JobPayloadSerializerRegistry([new JsonJobPayloadSerializer(new JsonSerializerOptions { MaxDepth = 128 })]);
        var shallowRegistry = new JobPayloadSerializerRegistry([new JsonJobPayloadSerializer(new JsonSerializerOptions { MaxDepth = 16 })]);
        Assert.Equal(128, JobPayload.MaxJsonDepth(deepRegistry));
        Assert.Equal(64, JobPayload.MaxJsonDepth(shallowRegistry));
        Assert.Equal(64, JobPayload.MaxJsonDepth(null));

        var outboxRow = new ClaimOutboxRow(
            JobRef: Guid.NewGuid(),
            JobNamespace: "ns",
            JobName: "deep",
            InputFormatId: JobPayloadFormat.Json.Id,
            Input: depth100,
            IdempotencyKey: null,
            CorrelationKey: null,
            ConcurrencyKey: null,
            PriorityCode: null,
            NextRunAtUtc: null,
            DelaySeconds: null,
            MetaJson: null,
            TenantName: null,
            Lane: null,
            FailureCount: 0,
            Id: 1
        );
        Assert.Throws<OutboxContractException>(() => OutboxRequestReconstruction.ToRequest(outboxRow, 1 << 20));
        var reconstructed = OutboxRequestReconstruction.ToRequest(outboxRow, 1 << 20, JobPayload.MaxJsonDepth(deepRegistry));
        Assert.Equal(JobPayloadFormat.Json, reconstructed.Input.Format);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{\"a\":1,}")]
    [InlineData("{\"a\":1} // note")]
    [InlineData("1 2")]
    [InlineData("{broken")]
    [InlineData("hello")]
    public void FromBytes_AnythingButOneStrictJsonValue_Throws(string json)
    {
        Assert.Throws<ArgumentException>(() => JobPayload.FromBytes(JobPayloadFormat.Json, Encoding.UTF8.GetBytes(json)));
        Assert.Throws<ArgumentException>(() => JobPayload.CopyBytes(JobPayloadFormat.Json, Encoding.UTF8.GetBytes(json)));
    }

    [Theory]
    [InlineData("[1,2,]")]
    [InlineData("[1,2] /* note */")]
    public void Serializer_reads_strict_json_only(string json) =>
        Assert.ThrowsAny<JsonException>(() =>
            JsonJobPayloadSerializer.Default.Deserialize<int[]>(JobPayload.Trusted(JobPayloadFormat.Json, Encoding.UTF8.GetBytes(json)))
        );

    [Fact]
    public void Trusted_SkipsTheJsonCheck() =>
        Assert.Equal("{broken"u8.ToArray(), JobPayload.Trusted(JobPayloadFormat.Json, "{broken"u8.ToArray()).Data.ToArray());

    [Fact]
    public void Json_StringHoldingNul_IsEscaped()
    {
        Assert.Equal("\"a\\u0000b\""u8.ToArray(), JobPayload.Json("a\0b").Data.ToArray());
    }

    [Fact]
    public void FromBytes_InvalidUtf8UnderJson_Throws()
    {
        var ex = Assert.Throws<ArgumentException>(() => JobPayload.FromBytes(JobPayloadFormat.Json, [0x7B, 0xFF, 0x7D]));

        Assert.Contains("json", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CopyBytes_NulUnderJson_Throws()
    {
        Assert.Throws<ArgumentException>(() => JobPayload.CopyBytes(JobPayloadFormat.Json, "{\"a\":\"\0\"}"u8));
    }

    [Fact]
    public void Json_MultiByteUtf8_RoundTrips()
    {
        const string text = "Vončina 東京 \U0001F600";

        Assert.Equal(text, JsonJobPayloadSerializer.Default.Deserialize<string>(JobPayload.Json(text)));
    }

    private enum ShipmentState
    {
        Pending,
        InTransit,
    }

    private sealed record Shipment(DayOfWeek PickupDay, ShipmentState State);

    // A stored input holds an enum by its name in camel case. A number, and a property name in another case, still read.
    [Fact]
    public void Json_writes_an_enum_as_its_camel_case_name_and_reads_a_name_or_a_number()
    {
        var shipment = new Shipment(DayOfWeek.Monday, ShipmentState.InTransit);
        var payload = JobPayload.Json(shipment);

        Assert.Equal("""{"pickupDay":"monday","state":"inTransit"}""", Encoding.UTF8.GetString(payload.Data.Span));
        Assert.Equal(shipment, JsonJobPayloadSerializer.Default.Deserialize<Shipment>(payload));
        Assert.Equal(shipment, Read("""{"pickupDay":1,"state":1}"""));
        Assert.Equal(shipment, Read("""{"PickupDay":"monday","STATE":"inTransit"}"""));

        static Shipment Read(string json) =>
            JsonJobPayloadSerializer.Default.Deserialize<Shipment>(
                JobPayload.FromBytes(JobPayloadFormat.Json, Encoding.UTF8.GetBytes(json))
            );
    }

    // Ids from 128 up are an application's own formats, and each keeps the name it was stored under.
    [Fact]
    public void A_stored_input_format_keeps_its_name_from_the_first_custom_id() =>
        Assert.Equal("msgpack", new GetDefinitionInputTemplateRow("Acme.Order", 128, "msgpack", null).InputFormat.Name);

    [Fact]
    public void A_format_is_none_built_in_or_custom_by_its_id()
    {
        Assert.Equal((true, false, false, "none"), Kind(default));
        Assert.Equal((false, true, false, "json"), Kind(JobPayloadFormat.Json));
        Assert.Equal((false, true, false, "bytes"), Kind(JobPayloadFormat.Bytes));
        Assert.Equal((false, false, true, "msgpack"), Kind(JobPayloadFormat.Custom(128, "msgpack")));
        Assert.Equal((false, false, true, "avro"), Kind(JobPayloadFormat.Custom(255, "avro")));

        static (bool, bool, bool, string) Kind(JobPayloadFormat format) => (format.IsNone, format.IsBuiltIn, format.IsCustom, format.Name);
    }

    [Fact]
    public void A_payload_of_no_format_holds_no_bytes()
    {
        Assert.Throws<ArgumentException>(() => JobPayload.FromBytes(JobPayloadFormat.None, [1]));
        Assert.True(JobPayload.FromBytes(JobPayloadFormat.None, []).Data.IsEmpty);
    }

    [Fact]
    public void The_bytes_serializer_carries_an_array_or_a_memory_and_names_any_other_type()
    {
        var serializer = BytesJobPayloadSerializer.Default;
        byte[] bytes = [1, 2, 3];

        Assert.Equal(bytes, serializer.Deserialize<byte[]>(serializer.Serialize(bytes)));
        Assert.Equal(bytes, serializer.Deserialize<ReadOnlyMemory<byte>>(serializer.Serialize<ReadOnlyMemory<byte>>(bytes)).ToArray());
        Assert.Equal(
            "BytesJobPayloadSerializer cannot serialize System.String. Expected byte[] or ReadOnlyMemory<byte>.",
            Assert.Throws<InvalidOperationException>(() => serializer.Serialize("text")).Message
        );
        Assert.Equal(
            "BytesJobPayloadSerializer cannot deserialize into System.String. Expected byte[] or ReadOnlyMemory<byte>.",
            Assert.Throws<InvalidOperationException>(() => serializer.Deserialize<string>(JobPayload.Bytes(bytes))).Message
        );
    }

    [Fact]
    public void BinaryFormats_CarryNulAndInvalidUtf8()
    {
        byte[] bytes = [0x00, 0xFF, 0x00];

        Assert.Equal(bytes, JobPayload.Bytes(bytes).Data.ToArray());
        Assert.Equal(bytes, JobPayload.CopyBytes(JobPayloadFormat.Custom(200, "msgpack"), bytes).Data.ToArray());
    }
}
