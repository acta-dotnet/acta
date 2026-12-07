using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;
using Attempt = Acta.Tests.Conformance.Testing.ClaimedAttempt;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// Conformance for fenced batched child fan-out (<c>MapAsync</c> via <c>enqueue_jobs</c>): a superseded parent
/// attempt starts zero children and is fenced out, while the holding attempt batches its children cleanly.
/// </summary>
[ConformanceSpec(
    "child-jobs.group-fence",
    "A fenced map batch starts children only while its parent attempt holds the lease",
    Area = "ChildJobs",
    Contract = "A superseded parent attempt's MapAsync throws ExecutionFencedException and inserts zero children, and mixed or null parent ids are rejected."
)]
[Deploys("add-numbers")]
public sealed class ChildGroupFenceSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<ChildGroupFenceSpec>>
{
    private ExecutionOperations Execution => Services.GetRequiredService<ExecutionOperations>();

    [Theory(DisplayName = "A superseded map fan-out inserts no children, while the current attempt batches all of them")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Superseded_map_fan_out_inserts_no_children(bool sameWorker)
    {
        var ct = TestContext.Current.CancellationToken;
        var worker = await ChaosSpecHelpers.WorkerIdAsync(Db, Runtime.RegisteredNamespaceIds[TestNamespace], ct);
        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3))),
            ct
        );

        using var old = await ClaimAsync(enqueued, worker, ct);
        Assert.Equal(ControlAction.Applied, (await Jobs.CancelAsync(JobLookup.ById(enqueued.JobId), ct: ct)).Action);
        Assert.Equal(ControlAction.Applied, (await Jobs.RestartAsync(JobLookup.ById(enqueued.JobId), ct: ct)).Action);
        var nextWorker = sameWorker
            ? worker
            : (
                await WorkerTestOps.StartAsync(Services, TestNamespace, "test", null, "map-fence-host", "v1", null, null, 4246, 4, ct)
            ).WorkerId;
        using var current = await ClaimAsync(enqueued, nextWorker, ct);
        Assert.Equal(old.Claim.ExecutionNumber + 1, current.Claim.ExecutionNumber);

        var before = await HandlerRows.RenderAsync(Services, enqueued.JobId, withState: true, ct);
        await Assert.ThrowsAsync<ExecutionFencedException>(() =>
            old.Ctx.MapAsync("batch", (int[])[1, 2, 3, 4], k => k, k => new AddNumbers(k, k))
        );
        Assert.True(old.Ctx.Fenced);
        Assert.True(old.Ctx.CancellationToken.IsCancellationRequested);
        Assert.False(old.Ctx.EndsJob(new NotSupportedException("never retried")));
        Assert.Equal(before, await HandlerRows.RenderAsync(Services, enqueued.JobId, withState: true, ct));
        Assert.Empty((await Execution.ListChildJobIdsAsync(current.Claim.JobId, ct)).ChildJobIds);

        var suspended = await Assert.ThrowsAsync<SignalSuspendSignal>(() =>
            current.Ctx.MapAsync("batch", (int[])[1, 2, 3, 4], k => k, k => new AddNumbers(k, k))
        );
        Assert.Equal("Child 'batch/1' pending.", suspended.Message);

        var children = await Db.From<JobEntity>().Where(j => j.ParentJobId == current.Claim.JobId).ToListAsync(ct);
        Assert.Equal("batch/1,batch/2,batch/3,batch/4", string.Join(",", children.Select(c => c.IdempotencyKey).Order()));

        var landed = await Execution.CompleteAsync(current.WorkerId, CompletionTestOps.Landing(current.Claim), ct);
        Assert.Equal(CompleteExecutionsAction.Completed, landed.Action);
    }

    [Fact(DisplayName = "A fenced child batch refuses a cancelled parent as fenced and rejects mixed or null parent ids")]
    public async Task Fenced_batch_rejects_cancelled_parent_and_mismatched_parents()
    {
        var ct = TestContext.Current.CancellationToken;
        var worker = await ChaosSpecHelpers.WorkerIdAsync(Db, Runtime.RegisteredNamespaceIds[TestNamespace], ct);
        var parent = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3))),
            ct
        );
        var otherParent = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(4, 5))),
            ct
        );
        using var attempt = await ClaimAsync(parent, worker, ct);
        var jobsOps = Services.GetRequiredService<JobsOperations>();
        var payload = JobPayload.Json(new AddNumbers(1, 1));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            jobsOps.EnqueueJobsAsync(
                [
                    new EnqueueJobRequest(TestNamespace, "add-numbers", payload, IdempotencyKey: "m/1", ParentJobId: parent.JobId),
                    new EnqueueJobRequest(TestNamespace, "add-numbers", payload, IdempotencyKey: "m/2", ParentJobId: otherParent.JobId),
                ],
                attempt.Fence,
                ct
            )
        );
        await Assert.ThrowsAsync<ArgumentException>(() =>
            jobsOps.EnqueueJobsAsync(
                [new EnqueueJobRequest(TestNamespace, "add-numbers", payload, IdempotencyKey: "m/3", ParentJobId: null)],
                attempt.Fence,
                ct
            )
        );
        Assert.Empty((await Execution.ListChildJobIdsAsync(parent.JobId, ct)).ChildJobIds);

        Assert.Equal(ControlAction.Applied, (await Jobs.CancelAsync(JobLookup.ById(parent.JobId), ct: ct)).Action);

        await Assert.ThrowsAsync<ExecutionFencedException>(() =>
            jobsOps.EnqueueJobsAsync(
                [
                    new EnqueueJobRequest(TestNamespace, "add-numbers", payload, IdempotencyKey: "c/1", ParentJobId: parent.JobId),
                    new EnqueueJobRequest(TestNamespace, "add-numbers", payload, IdempotencyKey: "c/2", ParentJobId: parent.JobId),
                ],
                attempt.Fence,
                ct
            )
        );
        await Assert.ThrowsAsync<ExecutionFencedException>(() =>
            jobsOps.EnqueueJobsAsync(
                [new EnqueueJobRequest(TestNamespace, "add-numbers", payload, IdempotencyKey: "c/3", ParentJobId: parent.JobId)],
                attempt.Fence,
                ct
            )
        );
        Assert.Empty((await Execution.ListChildJobIdsAsync(parent.JobId, ct)).ChildJobIds);
    }

    [Fact(DisplayName = "A superseded map fan-out targeting a suspended tenant is refused as fenced, not masked as tenant suspended")]
    public async Task Superseded_map_fan_out_under_suspended_tenant_is_refused_as_fenced()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = Unique("fenced-tenant");
        await Jobs.Tenants.RegisterAsync(tenant, ct: ct);
        var worker = await ChaosSpecHelpers.WorkerIdAsync(Db, Runtime.RegisteredNamespaceIds[TestNamespace], ct);
        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3)), TenantName: tenant),
            ct
        );

        using var old = await ClaimAsync(enqueued, worker, ct);
        Assert.Equal(ControlAction.Applied, (await Jobs.CancelAsync(JobLookup.ById(enqueued.JobId), ct: ct)).Action);
        Assert.Equal(ControlAction.Applied, (await Jobs.RestartAsync(JobLookup.ById(enqueued.JobId), ct: ct)).Action);
        using var current = await ClaimAsync(enqueued, worker, ct);

        // Winning attempt creates batch/1..2 before the tenant is suspended; a stale fenced batch naming those
        // children directly AND a stale MapAsync starting new children must both fail with ExecutionFencedException
        // rather than TenantSuspended (so the fence is never masked by tenant suspension).
        await Assert.ThrowsAsync<SignalSuspendSignal>(() =>
            current.Ctx.MapAsync("batch", (int[])[1, 2], k => k, k => new AddNumbers(k, k), o => o.TenantName(tenant))
        );
        Assert.Equal(ControlAction.Applied, (await Jobs.Tenants.SuspendAsync(tenant, "maintenance", ct)).Action);

        var jobsOps = Services.GetRequiredService<JobsOperations>();
        var payload = JobPayload.Json(new AddNumbers(1, 1));
        await Assert.ThrowsAsync<ExecutionFencedException>(() =>
            jobsOps.EnqueueJobsAsync(
                [
                    new EnqueueJobRequest(
                        TestNamespace,
                        "add-numbers",
                        payload,
                        IdempotencyKey: "batch/1",
                        ParentJobId: enqueued.JobId,
                        TenantName: tenant
                    ),
                    new EnqueueJobRequest(
                        TestNamespace,
                        "add-numbers",
                        payload,
                        IdempotencyKey: "batch/2",
                        ParentJobId: enqueued.JobId,
                        TenantName: tenant
                    ),
                ],
                old.Fence,
                ct
            )
        );

        await Assert.ThrowsAsync<ExecutionFencedException>(() =>
            old.Ctx.MapAsync("batch-new", (int[])[1, 2], k => k, k => new AddNumbers(k, k), o => o.TenantName(tenant))
        );
        Assert.True(old.Ctx.Fenced);
        Assert.Equal(2, (await Execution.ListChildJobIdsAsync(enqueued.JobId, ct)).ChildJobIds.Count);
    }

    [Fact(
        DisplayName = "A superseded scalar child start targeting a suspended tenant is refused as fenced, not masked as tenant suspended"
    )]
    public async Task Superseded_scalar_child_under_suspended_tenant_is_refused_as_fenced()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = Unique("fenced-scalar-tenant");
        await Jobs.Tenants.RegisterAsync(tenant, ct: ct);
        var worker = await ChaosSpecHelpers.WorkerIdAsync(Db, Runtime.RegisteredNamespaceIds[TestNamespace], ct);
        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3)), TenantName: tenant),
            ct
        );

        using var old = await ClaimAsync(enqueued, worker, ct);
        Assert.Equal(ControlAction.Applied, (await Jobs.CancelAsync(JobLookup.ById(enqueued.JobId), ct: ct)).Action);
        Assert.Equal(ControlAction.Applied, (await Jobs.RestartAsync(JobLookup.ById(enqueued.JobId), ct: ct)).Action);
        using var current = await ClaimAsync(enqueued, worker, ct);

        // Current attempt creates child-existing before the tenant is suspended; stale scalar enqueues naming either
        // that existing key or a fresh key under the suspended tenant must both fail with ExecutionFencedException.
        var existing = await current.Ctx.EnqueueChildAsync(
            "child-existing",
            TestNamespace,
            "add-numbers",
            JobPayload.Json(new AddNumbers(1, 1)),
            o => o.TenantName(tenant)
        );
        Assert.Equal(EnqueueJobAction.Inserted, existing.Action);
        Assert.Equal(ControlAction.Applied, (await Jobs.Tenants.SuspendAsync(tenant, "maintenance", ct)).Action);

        var jobsOps = Services.GetRequiredService<JobsOperations>();
        var payload = JobPayload.Json(new AddNumbers(9, 9));
        await Assert.ThrowsAsync<ExecutionFencedException>(() =>
            jobsOps.EnqueueChildAsync(
                new EnqueueJobRequest(
                    TestNamespace,
                    "add-numbers",
                    payload,
                    IdempotencyKey: "child-existing",
                    ParentJobId: enqueued.JobId,
                    TenantName: tenant
                ),
                old.Fence,
                ct
            )
        );

        await Assert.ThrowsAsync<ExecutionFencedException>(() =>
            old.Ctx.EnqueueChildAsync("child-new", TestNamespace, "add-numbers", payload, o => o.TenantName(tenant))
        );
        Assert.True(old.Ctx.Fenced);
        Assert.True(old.Ctx.CancellationToken.IsCancellationRequested);
        Assert.Equal(existing.JobId, Assert.Single((await Execution.ListChildJobIdsAsync(enqueued.JobId, ct)).ChildJobIds));

        var landed = await Execution.CompleteAsync(current.WorkerId, CompletionTestOps.Landing(current.Claim), ct);
        Assert.Equal(CompleteExecutionsAction.Completed, landed.Action);
    }

    private Task<Attempt> ClaimAsync(EnqueueJobResponse job, int workerId, CancellationToken ct) =>
        Attempt.ClaimAsync(Services, TestNamespace, Runtime.RegisteredNamespaceIds[TestNamespace], "add-numbers", job, workerId, ct);
}
