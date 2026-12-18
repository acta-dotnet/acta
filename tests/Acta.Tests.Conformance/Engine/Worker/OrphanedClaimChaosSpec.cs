using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Engine.Worker;

/// <summary>
/// A claim that committed and lost its answer: the row is leased by this worker and nothing in the process holds
/// it. The heartbeat renews only what the process holds, so the lease lapses and recovery returns the row to Ready,
/// charged like a crash after the start, since the claim started it.
/// </summary>
[ConformanceSpec(
    "runtime.orphaned-claim",
    "A claim whose answer was lost lapses to recovery",
    Area = "Runtime",
    Contract = "A row leased by this worker that no attempt holds is not renewed by the heartbeat, and recovery returns it to Ready once its lease lapses."
)]
[Deploys("chaos-counting")]
public sealed class OrphanedClaimChaosSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<OrphanedClaimChaosSpec>>
{
    private StoreFaultPlan _faults = null!;

    protected override void ConfigureServices(IServiceCollection services, string testNamespace)
    {
        base.ConfigureServices(services, testNamespace);
        _faults = services.AddStoreFaultInjection();
    }

    [Fact(DisplayName = "An Executing row whose claim answer was lost is not renewed and is reclaimed charged, like a crash after start")]
    public async Task Lost_claim_answer_on_an_executing_row_lapses_charged()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await ChaosSpecHelpers.EnqueueNoPayloadAsync(Jobs, TestNamespace, "chaos-counting", ct);
        var namespaceId = await ChaosSpecHelpers.NamespaceIdAsync(Db, TestNamespace, ct);
        var workerId = await ChaosSpecHelpers.WorkerIdAsync(Db, namespaceId, ct);

        // A claim starts the execution, so a lost answer leaves the row Executing. Staged straight against
        // the store under the runtime's own worker id, so the runtime holds the lease and knows nothing about it.
        var claim = await SpecWaits.RepeatUntilAsync(
            () =>
                Services
                    .GetRequiredService<ExecutionOperations>()
                    .ClaimJobsAsync(new ClaimOptions(namespaceId, workerId, MaxBatch: 1), 60, ct),
            answer => answer.Jobs.Count > 0,
            ct
        );
        Assert.Equal(enqueued.JobId, Assert.Single(claim.Jobs).JobId);
        Assert.Equal(JobStatus.Executing, (await Jobs.GetStatusAsync(enqueued, ct))?.Status);

        await LapsesToRecoveryAsync(enqueued.JobId, expectedFailures: 1, ct);

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(JobStatus.Succeeded, (await Jobs.GetStatusAsync(enqueued, ct))?.Status);
        Assert.Equal(1, ChaosProbes.CountingInvocations[enqueued.JobId]);
    }

    // A heartbeat leaves the lease where the claim put it; once it lapses, recovery returns the row to Ready.
    private async Task LapsesToRecoveryAsync(long jobId, int expectedFailures, CancellationToken ct)
    {
        var claimedLease = (await ReadJobAsync(jobId, ct)).LeaseExpiresAtUtc;
        await SpecWaits.OutlastAsync(TimeSpan.FromMilliseconds(5), ct);
        await RunAnsweredHeartbeatAsync(ct);
        Assert.Equal(claimedLease, (await ReadJobAsync(jobId, ct)).LeaseExpiresAtUtc);

        await ChaosSpecHelpers.ExpireLeaseAsync(Db, jobId, ct);
        Assert.Equal(1, await ChaosSpecHelpers.ReclaimAsync(Services, Runtime.RegisteredNamespaceIds[TestNamespace], ct));
        var reclaimed = await ReadJobAsync(jobId, ct);
        Assert.Equal(JobStatus.Ready, reclaimed.Status);
        Assert.Null(reclaimed.LeasedByWorkerId);
        Assert.Equal(expectedFailures, reclaimed.FailureCount);
    }
}
