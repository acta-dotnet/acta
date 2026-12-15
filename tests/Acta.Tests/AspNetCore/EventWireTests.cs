using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Acta.AspNetCore;
using Acta.Tests.AspNetCore.Fakes;
using Xunit;

namespace Acta.Tests.AspNetCore;

/// <summary>
/// An event's two ids go out as JSON strings, since a 64-bit id passes 2^53 and a JavaScript number rounds it there, and the
/// event names its subject's public identity beside them.
/// </summary>
public sealed class EventWireTests
{
    // 2^53 + 1 and 2^53 + 3: the first integers a double cannot hold.
    private const long EventId = 9_007_199_254_740_993;
    private const long EntityId = 9_007_199_254_740_995;

    private static readonly ListEventsItem Event = new(
        EventId: EventId,
        EventCode: EventCode.DefinitionOverridesUpdated,
        CreatedAtUtc: new DateTime(2026, 6, 12, 6, 0, 0, DateTimeKind.Utc),
        JobNamespace: "billing",
        Entity: EntityKind.Definition,
        EntityId: EntityId,
        Subject: "billing/send-invoice",
        JobName: "send-invoice",
        JobRef: null,
        LineageRootJobId: null,
        LineageRootJobRef: null,
        DefinitionId: 5,
        TenantId: null,
        TenantName: null,
        WorkerId: null,
        WorkerRef: null,
        ExecutionNumber: null,
        DurationMs: null,
        WaitMs: null,
        Message: null,
        Actor: "op-1",
        DetailsText: null
    );

    [Fact]
    public void The_generated_context_writes_both_ids_as_strings_of_their_digits_and_reads_them_back()
    {
        var json = ActaApiResponseJsonContext.Serialize(
            new ListEventsResponse([Event], null, false, 50, null),
            ActaApiResponseJsonContext.Relaxed.ListEventsResponse
        );

        var item = JsonNode.Parse(json)!["items"]![0]!;
        Assert.Equal(JsonValueKind.String, item["eventId"]!.GetValueKind());
        Assert.Equal("9007199254740993", item["eventId"]!.GetValue<string>());
        Assert.Equal("9007199254740995", item["entityId"]!.GetValue<string>());
        Assert.Equal("billing/send-invoice", item["subject"]!.GetValue<string>());
        var read = Assert.Single(JsonSerializer.Deserialize<ListEventsResponse>(json, JsonSerializerOptions.Web)!.Items);
        Assert.Equal((EventId, EntityId), (read.EventId, read.EntityId));
    }

    // A host that writes the record through its own options gets the same strings: the members carry their number handling.
    [Fact]
    public void Default_options_write_both_ids_as_strings_and_read_them_back()
    {
        var json = JsonSerializer.Serialize(Event);

        Assert.Contains("\"EventId\":\"9007199254740993\"", json, StringComparison.Ordinal);
        Assert.Contains("\"EntityId\":\"9007199254740995\"", json, StringComparison.Ordinal);
        var read = JsonSerializer.Deserialize<ListEventsItem>(json)!;
        Assert.Equal((EventId, EntityId), (read.EventId, read.EntityId));
    }

    [Theory]
    [InlineData("/acta/api/v1/events")]
    [InlineData("/acta/api/v1/jobs/{found}/events")]
    [InlineData("/acta/api/v1/definitions/billing/send-invoice/events")]
    public async Task Every_events_route_writes_both_ids_as_strings_and_the_subject(string path)
    {
        var fakes = new FakeOperations();
        fakes.Ledger.ListEvents = (_, _) => Task.FromResult(new ListEventsResponse([Event], null, false, 50, null));
        var (app, client) = await TestDashboardHost.StartAsync(fakes: fakes);
        await using var _ = app;

        var response = await client.GetAsync(
            path.Replace("{found}", FakeJobs.FoundJobRef.ToString(), StringComparison.Ordinal),
            TestContext.Current.CancellationToken
        );
        var item = JsonNode.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!["items"]![0]!;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("9007199254740993", item["eventId"]!.GetValue<string>());
        Assert.Equal("9007199254740995", item["entityId"]!.GetValue<string>());
        Assert.Equal("billing/send-invoice", item["subject"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_entity_id_filter_reads_its_digits_as_the_id()
    {
        var fakes = new FakeOperations();
        var (app, client) = await TestDashboardHost.StartAsync(fakes: fakes);
        await using var _ = app;

        var response = await client.GetAsync(
            "/acta/api/v1/events?entity=definition&entityId=9007199254740995",
            TestContext.Current.CancellationToken
        );

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            (EntityKind.Definition, (long?)EntityId),
            (fakes.Ledger.LastEventsQuery!.Entity, fakes.Ledger.LastEventsQuery.EntityId)
        );
    }
}
