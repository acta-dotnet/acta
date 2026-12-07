using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Workers;

/// <summary>
/// Conformance for the always-on heartbeat (<c>extend_worker_leases</c>). Default lease TTL, so a
/// freshly-claimed lease is live: the heartbeat pushes a held lease further out and stamps the worker's
/// <c>last_seen_at_utc</c>, and a direct <c>reclaim_stuck_jobs</c> sweep leaves the live lease alone. A
/// lease the process does not hold is not renewed and lapses to recovery.
/// </summary>
[ConformanceSpec(
    "extend-worker-leases.heartbeat",
    "Heartbeat extends a held lease and stamps last_seen",
    Area = "Execution",
    Contract = "The heartbeat extends a held lease without a version bump and stamps last_seen, while a leased row the process does not hold lapses to recovery."
)]
[Deploys("add-numbers", "chaos-counting")]
public sealed class ExtendWorkerLeasesSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<ExtendWorkerLeasesSpec>>
{
    [Fact(DisplayName = "The heartbeat pushes a held lease further out, advances worker last_seen, and the lease survives a reclaim sweep")]
    public async Task Heartbeat_extends_a_live_lease_and_reclaim_leaves_it_alone()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];

        var workerBefore = await Db.From<WorkerEntity>().Where(w => w.NamespaceId == ns).SingleOrDefaultAsync(ct);
        Assert.NotNull(workerBefore);
        var workerId = workerBefore!.Id;
        var lastSeenBefore = workerBefore.LastSeenAtUtc;

        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3))),
            ct
        );
        var leaseTtl = Services.GetRequiredService<IOptions<JobsOptions>>().Value.Advanced.LeaseTtlSeconds;
        var claim = await Services.GetRequiredService<ExecutionOperations>().ClaimJobAsync(ns, workerId, leaseTtl, enqueued, ct);
        var claimedRow = Assert.Single(claim);
        var leaseAfterClaim = (await ReadJobAsync(enqueued.JobId, ct))!.LeaseExpiresAtUtc;

        var answer = await ExtendUntilLaterAsync(
            new ExtendWorkerLeasesCommand(workerId, leaseTtl, false, [(enqueued.JobId, claimedRow.ExecutionNumber)], []),
            enqueued.JobId,
            leaseAfterClaim,
            ct
        );
        Assert.Equal(new ExtendWorkerLeasesLease(enqueued.JobId, claimedRow.ExecutionNumber, Renewed: true), Assert.Single(answer.Leases));
        var definitions = await Db.From<DefinitionEntity>().Where(d => d.NamespaceId == ns).ToListAsync(ct);
        Assert.Equal(definitions.Max(d => d.ModifiedAtUtc), answer.DefinitionsModifiedAtUtc);

        var job = await ReadJobAsync(enqueued.JobId, ct);
        Assert.Equal(JobStatusCode.Executing, job!.Status);
        Assert.NotNull(job.LeaseExpiresAtUtc);
        Assert.True(job.LeaseExpiresAtUtc > leaseAfterClaim, "heartbeat should push the lease further out");

        var workerAfter = await Db.From<WorkerEntity>().Where(w => w.Id == workerId).SingleOrDefaultAsync(ct);
        Assert.NotNull(workerAfter);
        Assert.True(workerAfter!.LastSeenAtUtc > lastSeenBefore, "heartbeat should advance last_seen_at_utc");

        // A live (heartbeat-fresh) lease is not stuck - reclaim finds nothing and leaves it claimed.
        Assert.Equal(
            0,
            (
                await Services
                    .GetRequiredService<ExecutionOperations>()
                    .ReclaimStuckJobsAsync(ns, releasedWorkerIds: null, after: default, ct)
            ).Reclaimed
        );
        var still = await ReadJobAsync(enqueued.JobId, ct);
        Assert.Equal(JobStatusCode.Executing, still!.Status);
        Assert.Equal(workerId, still.LeasedByWorkerId);
    }

    [Fact(DisplayName = "A heartbeat from a worker marked Dead makes it Active again and records worker.started, once")]
    public async Task A_dead_worker_that_heartbeats_records_its_return()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var worker = Assert.IsType<WorkerEntity>(await Db.From<WorkerEntity>().Where(w => w.NamespaceId == ns).SingleOrDefaultAsync(ct));
        var leaseTtl = Services.GetRequiredService<IOptions<JobsOptions>>().Value.Advanced.LeaseTtlSeconds;
        var started = await WorkerStartsAsync(worker.Id, ct);

        // Recovery marked it dead while its database was out of reach; the process itself never stopped.
        await Db.From<WorkerEntity>()
            .Where(w => w.Id == worker.Id)
            .UpdateOnlyAsync(() => new WorkerEntity { Status = WorkerStatusCode.Dead }, ct);
        var workers = Services.GetRequiredService<WorkersOperations>();
        await workers.ExtendWorkerLeasesAsync(new ExtendWorkerLeasesCommand(worker.Id, leaseTtl, false, [], []), ct);

        var revived = await Db.From<WorkerEntity>().Where(w => w.Id == worker.Id).SingleOrDefaultAsync(ct);
        Assert.Equal(WorkerStatusCode.Active, revived!.Status);
        Assert.Equal(started + 1, await WorkerStartsAsync(worker.Id, ct));

        // A live worker's heartbeat is not a start.
        await workers.ExtendWorkerLeasesAsync(new ExtendWorkerLeasesCommand(worker.Id, leaseTtl, false, [], []), ct);
        Assert.Equal(started + 1, await WorkerStartsAsync(worker.Id, ct));
    }

    private Task<int> WorkerStartsAsync(int workerId, CancellationToken ct) =>
        Db.From<EventEntity>()
            .Where(e => e.EntityCode == EntityCode.Worker && e.EntityId == workerId && e.EventCode == EventCode.WorkerStarted)
            .CountAsync(ct);

    [Fact(DisplayName = "The heartbeat leaves a claimed job's runtime version alone, and the job stays Executing")]
    public async Task Heartbeat_leaves_the_runtime_version_alone()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var worker = await Db.From<WorkerEntity>().Where(w => w.NamespaceId == ns).SingleOrDefaultAsync(ct);
        Assert.NotNull(worker);
        var workerId = worker!.Id;

        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3))),
            ct
        );
        var leaseTtl = Services.GetRequiredService<IOptions<JobsOptions>>().Value.Advanced.LeaseTtlSeconds;
        var claimed = Assert.Single(
            await Services.GetRequiredService<ExecutionOperations>().ClaimJobAsync(ns, workerId, leaseTtl, enqueued, ct)
        );
        var version = (await ReadJobAsync(enqueued.JobId, ct)).Version;

        // A lease refresh is not a claim-generation change: an operator verb's expected version must still hold.
        var extended = (
            await ExtendUntilRenewedAsync(
                new ExtendWorkerLeasesCommand(workerId, leaseTtl, false, [(enqueued.JobId, claimed.ExecutionNumber)], []),
                ct
            )
        ).Leases;
        Assert.Equal(new ExtendWorkerLeasesLease(enqueued.JobId, claimed.ExecutionNumber, Renewed: true), Assert.Single(extended));
        Assert.Equal(version, (await ReadJobAsync(enqueued.JobId, ct)).Version);

        var snapshot = await Jobs.GetAsync(enqueued, ct);
        Assert.Equal(JobStatusCode.Executing, snapshot!.Status);
    }

    [Fact(
        DisplayName = "A leased row the process does not hold is neither renewed nor answered, and recovery reclaims it once its lease lapses"
    )]
    public async Task A_leased_row_the_process_does_not_hold_lapses_to_recovery()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var workerId = await ChaosSpecHelpers.WorkerIdAsync(Db, ns, ct);
        var leaseTtl = Services.GetRequiredService<IOptions<JobsOptions>>().Value.Advanced.LeaseTtlSeconds;
        var execution = Services.GetRequiredService<ExecutionOperations>();
        var held = await ChaosSpecHelpers.EnqueueNoPayloadAsync(Jobs, TestNamespace, "chaos-counting", ct);
        var lost = await ChaosSpecHelpers.EnqueueNoPayloadAsync(Jobs, TestNamespace, "chaos-counting", ct);
        var heldClaim = Assert.Single(await execution.ClaimJobAsync(ns, workerId, leaseTtl, held, ct));
        var lostClaim = Assert.Single(await execution.ClaimJobAsync(ns, workerId, leaseTtl, lost, ct));
        var heldLease = (await ReadJobAsync(held.JobId, ct)).LeaseExpiresAtUtc;
        var lostLease = (await ReadJobAsync(lost.JobId, ct)).LeaseExpiresAtUtc;

        // The process holds the first row at its execution, beside an older execution of the same job, and the
        // second only at an execution the row has moved past: an attempt still unwinding after its job was claimed again.
        // The beat repeats until the held lease has moved, so a lost lease that had moved with it would show.
        var extended = (
            await ExtendUntilLaterAsync(
                new ExtendWorkerLeasesCommand(
                    workerId,
                    leaseTtl,
                    false,
                    [
                        (held.JobId, heldClaim.ExecutionNumber - 1),
                        (held.JobId, heldClaim.ExecutionNumber),
                        (lost.JobId, lostClaim.ExecutionNumber - 1),
                    ],
                    []
                ),
                held.JobId,
                heldLease,
                ct
            )
        ).Leases;

        Assert.Equal(new ExtendWorkerLeasesLease(held.JobId, heldClaim.ExecutionNumber, Renewed: true), Assert.Single(extended));
        Assert.Equal(lostLease, (await ReadJobAsync(lost.JobId, ct)).LeaseExpiresAtUtc);

        await ChaosSpecHelpers.ExpireLeaseAsync(Db, lost.JobId, ct);
        Assert.Equal(1, await ChaosSpecHelpers.ReclaimAsync(Services, ns, ct));
        var reclaimed = await ReadJobAsync(lost.JobId, ct);
        Assert.Equal(JobStatusCode.Ready, reclaimed.Status);
        Assert.Null(reclaimed.LeasedByWorkerId);
        Assert.Equal(1, reclaimed.FailureCount);
        Assert.Equal(JobStatusCode.Executing, (await ReadJobAsync(held.JobId, ct)).Status);
    }

    /// <summary>
    /// Repeats the heartbeat's lease extension until it renews a lease. The renewal skips a row another transaction
    /// holds and answers it unrenewed, which the loop's next beat makes up for.
    /// </summary>
    private Task<ExtendWorkerLeasesResponse> ExtendUntilRenewedAsync(ExtendWorkerLeasesCommand command, CancellationToken ct) =>
        SpecWaits.RepeatUntilAsync(
            () => Services.GetRequiredService<WorkersOperations>().ExtendWorkerLeasesAsync(command, ct),
            answer => answer.Leases.Any(lease => lease.Renewed),
            ct
        );

    /// <summary>
    /// Repeats the heartbeat until it renews a lease and <paramref name="jobId"/>'s lease is later than
    /// <paramref name="lease"/>. A lease is stamped now plus its TTL on the database clock, which ticks every few
    /// milliseconds on SQL Server, so a beat in the claim's own tick stamps the instant the claim did.
    /// </summary>
    private async Task<ExtendWorkerLeasesResponse> ExtendUntilLaterAsync(
        ExtendWorkerLeasesCommand command,
        long jobId,
        DateTime? lease,
        CancellationToken ct
    ) =>
        (
            await SpecWaits.RepeatUntilAsync(
                async () =>
                    (
                        Answer: await Services.GetRequiredService<WorkersOperations>().ExtendWorkerLeasesAsync(command, ct),
                        Lease: (await ReadJobAsync(jobId, ct)).LeaseExpiresAtUtc
                    ),
                beat => beat.Answer.Leases.Any(renewal => renewal.Renewed) && beat.Lease > lease,
                ct
            )
        ).Answer;
}
