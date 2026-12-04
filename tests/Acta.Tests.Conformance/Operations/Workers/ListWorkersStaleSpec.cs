using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Workers;

/// <summary>
/// Conformance for a listed worker's staleness: judged on the database clock against the worker's own expiry, the
/// instant the overview's stale count reads, so a host with another lease window reads the same answer.
/// </summary>
[ConformanceSpec(
    "list-workers.stale",
    "ListWorkers marks a live worker past its own expiry stale",
    Area = "Reads",
    Contract = "ListWorkers marks a live worker stale once its own expiry has passed on the database clock, whenever it was last "
        + "seen, and never a Dead one."
)]
[Deploys("add-numbers")]
public sealed class ListWorkersStaleSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<ListWorkersStaleSpec>>
{
    [Fact(DisplayName = "A live worker past its own expiry lists as stale whenever it was last seen, and a dead one does not")]
    public async Task Stale_follows_the_workers_own_expiry()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, fresh) = await WorkerTestOps.StartAsync(Services, TestNamespace, "test", null, "host-fresh", "v1", null, null, 0, 1, ct);
        var (_, expired) = await WorkerTestOps.StartAsync(
            Services,
            TestNamespace,
            "test",
            null,
            "host-expired",
            "v1",
            null,
            null,
            0,
            1,
            ct
        );
        var (_, silent) = await WorkerTestOps.StartAsync(Services, TestNamespace, "test", null, "host-silent", "v1", null, null, 0, 1, ct);
        var (_, dead) = await WorkerTestOps.StartAsync(Services, TestNamespace, "test", null, "host-dead", "v1", null, null, 0, 1, ct);

        // A minute past, and well inside what the suite's global reapers leave a worker past its expiry, so no concurrent
        // sweep turns the expired worker Dead.
        var past = DateTime.UtcNow.AddMinutes(-1);
        var hourAgo = DateTime.UtcNow.AddHours(-1);
        var ahead = DateTime.UtcNow.AddHours(1);
        // Heard from just now, by a worker whose own lease is shorter than this host's.
        await Db.From<WorkerEntity>().Where(w => w.Id == expired).UpdateOnlyAsync(() => new WorkerEntity { ExpiresAtUtc = past }, ct);
        // Silent for an hour, by a worker whose own lease is longer than this host's.
        await Db.From<WorkerEntity>()
            .Where(w => w.Id == silent)
            .UpdateOnlyAsync(() => new WorkerEntity { LastSeenAtUtc = hourAgo, ExpiresAtUtc = ahead }, ct);
        await Db.From<WorkerEntity>()
            .Where(w => w.Id == dead)
            .UpdateOnlyAsync(() => new WorkerEntity { Status = WorkerStatusCode.Dead, ExpiresAtUtc = past }, ct);

        var page = await Services.GetRequiredService<IJobs>().Workers.ListAsync(new ListWorkersQuery(TestNamespace, PageSize: 100), ct);
        var stale = page.Items.ToDictionary(worker => worker.WorkerId, worker => worker.Stale);

        Assert.False(stale[fresh]);
        Assert.True(stale[expired]);
        Assert.False(stale[silent]);
        Assert.False(stale[dead]);
    }
}
