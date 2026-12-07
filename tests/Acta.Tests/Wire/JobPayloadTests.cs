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

    [Fact]
    public void BinaryFormats_CarryNulAndInvalidUtf8()
    {
        byte[] bytes = [0x00, 0xFF, 0x00];

        Assert.Equal(bytes, JobPayload.Bytes(bytes).Data.ToArray());
        Assert.Equal(bytes, JobPayload.CopyBytes(JobPayloadFormat.Custom(200, "msgpack"), bytes).Data.ToArray());
    }
}
