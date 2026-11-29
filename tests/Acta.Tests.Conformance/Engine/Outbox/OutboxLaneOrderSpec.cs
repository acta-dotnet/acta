using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Engine.Outbox;

/// <summary>
/// The relay claims a lane's rows in staging order, one at a time, so a lane staged in sequence through the
/// outbox runs in the order its rows were staged. Priority reorders nothing on the way; it still applies to the
/// enqueued jobs. What holds a lane behind a waiting row is <c>outbox.lane-hold</c>.
/// </summary>
[ConformanceSpec(
    "outbox.lane-order",
    "Rows staged into one lane relay in staging order whatever their priority",
    Area = "Outbox",
    Contract = "The relay claims a lane's rows in staging order, so a lane's rows reach the ledger in that order however their priorities differ."
)]
public sealed class OutboxLaneOrderSpec : OutboxRelayIntegrationBase
{
    [Fact(DisplayName = "A low-priority row staged first leads its lane ahead of a high-priority row staged after it")]
    public async Task Staging_order_wins_over_priority()
    {
        var ct = TestContext.Current.CancellationToken;
        await Fixture.StageInOneTransactionAsync(
            SourceTable,
            [Step("first-" + TestId, JobPriorityCode.Bulk), Step("second-" + TestId, JobPriorityCode.Critical)]
        );

        await SpecWaits.RepeatUntilAsync(
            async () =>
            {
                await Relay(SourceStore, OwnedSubmission).RunTickAsync(TickOptions(), ct);
                return await Fixture.CountOutboxAsync(SourceTable);
            },
            remaining => remaining == 0,
            ct
        );

        var first = await ReadJobAsync((await JobAsync("first-" + TestId, ct)).JobId, ct);
        var second = await ReadJobAsync((await JobAsync("second-" + TestId, ct)).JobId, ct);
        Assert.True(first.LanePosition < second.LanePosition, "the row staged first was enqueued second");
        Assert.Equal(JobStatusCode.Ready, first.Status);
        Assert.Equal(JobStatusCode.Blocked, second.Status);
    }

    private EnqueueJobRequest Step(string idempotencyKey, JobPriorityCode priority) =>
        new(
            TestNamespace,
            "lane-step",
            JobPayload.Json(new LaneStep("staged", idempotencyKey)),
            IdempotencyKey: idempotencyKey,
            Priority: priority,
            Lane: "staged"
        );

    private async Task<(long JobId, string IdempotencyKey)> JobAsync(string idempotencyKey, CancellationToken ct)
    {
        var job = (
            await Db.From<JobEntity>()
                .Where(j => j.NamespaceId == NamespaceId && j.IdempotencyKey == idempotencyKey)
                .SingleOrDefaultAsync(ct)
        )!;
        return (job.Id, idempotencyKey);
    }
}
