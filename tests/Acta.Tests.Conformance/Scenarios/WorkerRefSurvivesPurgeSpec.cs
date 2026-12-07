using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// Conformance for worker identity across retention: an event names its worker by <c>worker_id</c> alone, so the
/// sweep keeps a terminal worker's row as long as its events and the joined <c>workerRef</c> keeps resolving on
/// every event that survives.
/// </summary>
[ConformanceSpec(
    "worker-ref.survives-purge",
    "A worker's events keep resolving its ref through retention",
    Area = "Retention",
    Contract = "Retention keeps a terminal worker's row while its events last, so their joined worker ref resolves."
)]
[Deploys("add-numbers")]
public sealed class WorkerRefSurvivesPurgeSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<WorkerRefSurvivesPurgeSpec>>
{
    [Fact(
        DisplayName = "Aged completion and lifecycle events still resolve their stopped worker's ref after a sweep with the default window"
    )]
    public async Task Aged_events_resolve_their_worker_ref_after_a_default_sweep()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var execution = Services.GetRequiredService<ExecutionOperations>();
        var workerRef = WorkerRef.New();
        var (_, workerId) = await WorkerTestOps.StartAsync(
            Services,
            TestNamespace,
            "test",
            null,
            "purge-host",
            "v1",
            null,
            null,
            4242,
            4,
            ct,
            workerRef.Value
        );

        // One attempt claimed and completed by this worker writes its succeeded event.
        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(1, 2))),
            ct
        );
        var claimed = Assert.Single(await execution.ClaimJobAsync(ns, workerId, 30, enqueued.JobId, ct));
        Assert.Equal(
            CompleteExecutionsAction.Completed,
            (await execution.CompleteAsync(workerId, CompletionTestOps.Landing(claimed), ct)).Action
        );
        await Services.GetRequiredService<WorkersOperations>().StopWorkerAsync(ns, workerId, ct);

        // Aged, but inside the default window.
        var agedAt = DateTime.UtcNow.AddDays(-(DefaultWindowDays - 30));
        await Db.From<WorkerEntity>().Where(w => w.Id == workerId).UpdateOnlyAsync(() => new WorkerEntity { LastSeenAtUtc = agedAt }, ct);
        await AgeWorkerEventsAsync(ns, workerId, agedAt, ct);

        await PurgeWithTheDefaultWindowAsync(ns, ct);

        Assert.NotNull(await Db.From<WorkerEntity>().Where(w => w.Id == workerId).SingleOrDefaultAsync(ct));
        var events = (await Jobs.Ledger.ListEventsAsync(new ListEventsQuery(Worker: workerRef, JobNamespace: TestNamespace), ct)).Items;
        Assert.Equal(
            [EventCode.JobExecutionSucceeded, EventCode.WorkerStarted, EventCode.WorkerStopped],
            events.Select(e => e.EventCode).Order()
        );
        Assert.All(events, e => Assert.Equal<WorkerRef?>(workerRef, e.WorkerRef));
    }

    [Fact(DisplayName = "A stopped worker that leases nothing is kept inside the window and reaped past it")]
    public async Task Stopped_worker_is_kept_inside_the_window_and_reaped_past_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var inside = await StoppedWorkerAgedAsync(ns, DefaultWindowDays - 1, ct);
        var past = await StoppedWorkerAgedAsync(ns, DefaultWindowDays + 1, ct);

        // Drained, because a single sweep passes over a row another transaction holds under READPAST.
        await RetentionTestOps.PurgeUntilAsync(
            Services,
            ns,
            DefaultWindowDays,
            1000,
            50,
            async () => await Db.From<WorkerEntity>().Where(w => w.Id == past).SingleOrDefaultAsync(ct) is null,
            ct
        );

        Assert.Null(await Db.From<WorkerEntity>().Where(w => w.Id == past).SingleOrDefaultAsync(ct));
        Assert.NotNull(await Db.From<WorkerEntity>().Where(w => w.Id == inside).SingleOrDefaultAsync(ct));
    }

    [Fact(DisplayName = "A terminal worker aged past the window survives a sweep while it still leases an Executing job")]
    public async Task Terminal_worker_survives_while_it_leases_an_executing_job()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var (workerId, _, _) = await AgedStoppedWorkerHoldingAJobAsync(ns, ct);

        // Recovery has not reclaimed the job yet, and will name this worker when it does.
        await PurgeWithTheDefaultWindowAsync(ns, ct);

        Assert.NotNull(await Db.From<WorkerEntity>().Where(w => w.Id == workerId).SingleOrDefaultAsync(ct));
    }

    [Fact(
        DisplayName = "A worker whose last heartbeat is past the window keeps its row and ref through a sweep after recovery orphans its job in its name"
    )]
    public async Task Recovery_event_keeps_its_worker_ref_through_a_sweep()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var (workerId, workerRef, jobRef) = await AgedStoppedWorkerHoldingAJobAsync(ns, ct);

        Assert.Equal(1, (await RecoverySweep.ReclaimAtLeastOneAsync(Services, ns, ct)).Reclaimed);
        await PurgeWithTheDefaultWindowAsync(ns, ct);

        Assert.NotNull(await Db.From<WorkerEntity>().Where(w => w.Id == workerId).SingleOrDefaultAsync(ct));
        var orphaned = Assert.Single(
            (await Jobs.Ledger.ListEventsAsync(new ListEventsQuery(Worker: workerRef, JobNamespace: TestNamespace), ct)).Items,
            e => e.JobRef == jobRef && e.EventCode == EventCode.JobExecutionOrphaned
        );
        Assert.Equal<WorkerRef?>(workerRef, orphaned.WorkerRef);
    }

    /// <summary>
    /// A worker that stopped while its job was still Executing, with its last heartbeat and its last write aged past
    /// the retention window and the job's lease lapsed: the state a cluster finds when it restarts long after.
    /// </summary>
    private async Task<(int WorkerId, WorkerRef WorkerRef, JobRef JobRef)> AgedStoppedWorkerHoldingAJobAsync(int ns, CancellationToken ct)
    {
        var workerRef = WorkerRef.New();
        var (_, workerId) = await WorkerTestOps.StartAsync(
            Services,
            TestNamespace,
            "test",
            null,
            "purge-host",
            "v1",
            null,
            null,
            4242,
            4,
            ct,
            workerRef.Value
        );
        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(1, 2))),
            ct
        );
        Assert.Single(await Services.GetRequiredService<ExecutionOperations>().ClaimJobAsync(ns, workerId, 30, enqueued.JobId, ct));
        await Services.GetRequiredService<WorkersOperations>().StopWorkerAsync(ns, workerId, ct);

        // Past the default window.
        var agedAt = DateTime.UtcNow.AddDays(-400);
        await Db.From<WorkerEntity>()
            .Where(w => w.Id == workerId)
            .UpdateOnlyAsync(() => new WorkerEntity { LastSeenAtUtc = agedAt, ModifiedAtUtc = agedAt }, ct);
        await ChaosSpecHelpers.ExpireLeaseAsync(Db, enqueued.JobId, ct);
        return (workerId, workerRef, enqueued.JobRef);
    }

    /// <summary>A worker that stopped cleanly and leases nothing, with its last heartbeat, its last write and its events aged.</summary>
    private async Task<int> StoppedWorkerAgedAsync(int ns, int days, CancellationToken ct)
    {
        var (_, workerId) = await WorkerTestOps.StartAsync(
            Services,
            TestNamespace,
            "test",
            null,
            "purge-host",
            "v1",
            null,
            null,
            4242,
            4,
            ct
        );
        await Services.GetRequiredService<WorkersOperations>().StopWorkerAsync(ns, workerId, ct);
        var agedAt = DateTime.UtcNow.AddDays(-days);
        await Db.From<WorkerEntity>()
            .Where(w => w.Id == workerId)
            .UpdateOnlyAsync(() => new WorkerEntity { LastSeenAtUtc = agedAt, ModifiedAtUtc = agedAt }, ct);
        await AgeWorkerEventsAsync(ns, workerId, agedAt, ct);
        return workerId;
    }

    private async Task AgeWorkerEventsAsync(int ns, int workerId, DateTime agedAt, CancellationToken ct)
    {
        var rows = await Db.From<EventEntity>().Where(e => e.NamespaceId == ns && e.WorkerId == workerId).ToListAsync(ct);
        foreach (var row in rows)
        {
            await Db.From<EventEntity>()
                .Where(e =>
                    e.NamespaceId == row.NamespaceId && e.WorkerId == row.WorkerId && e.CreatedAtUtc == row.CreatedAtUtc && e.Id == row.Id
                )
                .UpdateOnlyAsync(() => new EventEntity { CreatedAtUtc = agedAt }, ct);
        }
    }

    private static int DefaultWindowDays => (int)new JobsOptions().Retention.TotalDays;

    private Task PurgeWithTheDefaultWindowAsync(int ns, CancellationToken ct) =>
        RetentionTestOps.PurgeAsync(Services, ns, DefaultWindowDays, 1000, 50, ct);
}
