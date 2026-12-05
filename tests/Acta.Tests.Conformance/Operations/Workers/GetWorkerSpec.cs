using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Workers;

[ConformanceSpec(
    "get-worker.by-id",
    "GetWorker returns one worker by id and null for an unknown id",
    Area = "Reads",
    Contract = "GetWorker returns the durable worker projection matching the supplied id, stale as ListWorkers judges it, and null "
        + "when no row matches."
)]
[Deploys("add-numbers")]
public sealed class GetWorkerSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<GetWorkerSpec>>
{
    [Fact(DisplayName = "A known worker id returns its durable detail projection")]
    public async Task Returns_worker_for_known_id()
    {
        var ct = TestContext.Current.CancellationToken;
        var workerRef = WorkerRef.New();
        var started = await WorkerTestOps.StartAsync(
            Services,
            TestNamespace,
            "test",
            null,
            "detail-host",
            "deploy-detail",
            "engine-detail",
            ".NET detail",
            4242,
            12,
            ct,
            workerRef.Value
        );

        var worker = await Jobs.Workers.GetAsync(workerRef, ct);

        Assert.NotNull(worker);
        Assert.Equal(started.WorkerId, worker!.WorkerId);
        Assert.Equal(TestNamespace, worker.JobNamespace);
        Assert.Equal("detail-host", worker.HostName);
        Assert.Equal("deploy-detail", worker.DeploymentVersion);
        Assert.Equal("engine-detail", worker.EngineVersion);
        Assert.Equal(".NET detail", worker.DotnetVersion);
        Assert.Equal(4242, worker.ProcessId);
        Assert.Equal(12, worker.MaxConcurrentExecutors);
        Assert.True(worker.LastSeenAtUtc >= worker.StartedAtUtc);
        Assert.True(worker.ModifiedAtUtc >= worker.StartedAtUtc);
    }

    [Fact(DisplayName = "A live worker past its own expiry reads as stale, and one inside it does not")]
    public async Task Stale_follows_the_workers_own_expiry()
    {
        var ct = TestContext.Current.CancellationToken;
        var freshRef = WorkerRef.New();
        var expiredRef = WorkerRef.New();
        await WorkerTestOps.StartAsync(Services, TestNamespace, "test", null, "host-fresh", "v1", null, null, 0, 1, ct, freshRef.Value);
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
            ct,
            expiredRef.Value
        );
        // A minute past, and well inside what the suite's global reapers leave a worker past its expiry, so no concurrent
        // sweep turns the expired worker Dead.
        var past = DateTime.UtcNow.AddMinutes(-1);
        await Db.From<WorkerEntity>().Where(w => w.Id == expired).UpdateOnlyAsync(() => new WorkerEntity { ExpiresAtUtc = past }, ct);

        var fresh = await Jobs.Workers.GetAsync(freshRef, ct);
        var stale = await Jobs.Workers.GetAsync(expiredRef, ct);

        Assert.False(fresh!.Stale);
        Assert.True(stale!.Stale);
    }

    [Fact(DisplayName = "An unknown worker id returns null")]
    public async Task Returns_null_for_unknown_id()
    {
        var worker = await Jobs.Workers.GetAsync(WorkerRef.New(), TestContext.Current.CancellationToken);

        Assert.Null(worker);
    }
}
