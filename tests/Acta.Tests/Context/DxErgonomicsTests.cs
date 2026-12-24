using Acta.Tests.AspNetCore.Fakes;
using Xunit;

namespace Acta.Tests.Context;

/// <summary>
/// Ergonomic overloads and builders: <c>TryGetVariableAsync</c>, default <c>AlertAsync</c> severity,
/// <c>IdempotencyKey</c>, <c>Batch</c>, and parameterless <c>IJobs.ListAsync</c>.
/// </summary>
public sealed class DxErgonomicsTests
{
    private readonly record struct OrderInput(string OrderId);

    [Fact]
    public async Task TryGetVariableAsync_distinguishes_absent_from_default_value()
    {
        var ctx = new RecordingJobContext();

        var missing = await ctx.TryGetVariableAsync<int>("attempts");
        Assert.False(missing.Found);
        Assert.Equal(0, missing.Value);

        await ctx.SetVariableAsync("attempts", 0);
        var storedZero = await ctx.TryGetVariableAsync<int>("attempts");
        Assert.True(storedZero.Found);
        Assert.Equal(0, storedZero.Value);
    }

    [Fact]
    public async Task GetVariableOrDefaultAsync_answers_the_stored_value_and_the_default_when_absent()
    {
        var ctx = new RecordingJobContext();

        Assert.Null(await ctx.GetVariableOrDefaultAsync<string>("stage"));

        await ctx.SetVariableAsync("stage", "packed");
        Assert.Equal("packed", await ctx.GetVariableOrDefaultAsync<string>("stage"));
    }

    [Fact]
    public async Task AlertAsync_defaults_severity_to_warning()
    {
        var ctx = new RecordingJobContext();

        await ctx.AlertAsync("Payment delayed", "Gateway took longer than expected.");

        var alert = Assert.Single(ctx.Alerts);
        Assert.Equal(AlertSeverity.Warning, alert.Severity);
        Assert.Equal("Payment delayed", alert.Title);
    }

    [Fact]
    public void IdempotencyKey_and_Batch_reach_the_enqueued_request()
    {
        var options = new JobEnqueueOptionsBuilder().IdempotencyKey("charge-order:Order-42").Batch("nightly-2026").Build();
        Assert.Equal("charge-order:Order-42", options.IdempotencyKey);
        var tag = Assert.Single(options.Tags!);
        Assert.Equal("batch", tag.Name);
        Assert.Equal("nightly-2026", tag.Value);

        // Routing passes the key on as written.
        var serializers = new JobPayloadSerializerRegistry([JsonJobPayloadSerializer.Default]);
        var routing = new JobRequestRouting(serializers);
        var call = new JobCall<OrderInput>(new JobContract("shop", "charge-order", JobPayloadFormat.Json), new OrderInput("42"));
        var request = routing.FromCall(call, options);
        Assert.Equal("charge-order:Order-42", request.IdempotencyKey);
    }

    [Fact]
    public async Task ListAsync_defaults_to_empty_query()
    {
        IJobs jobs = new FakeJobs();

        var page = await jobs.ListAsync(ct: TestContext.Current.CancellationToken);

        Assert.Single(page.Items);
    }
}
