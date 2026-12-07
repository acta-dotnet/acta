using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;
using Attempt = Acta.Tests.Conformance.Testing.ClaimedAttempt;

namespace Acta.Tests.Conformance.Engine.Worker;

/// <summary>
/// Conformance for the execution fence on handler-originated alert raises, alert resolves, and lock acquisitions.
/// </summary>
[ConformanceSpec(
    "execution.fence-alerts-and-locks",
    "Superseded attempts cannot raise alerts, resolve alerts, or acquire locks",
    Area = "Execution",
    Contract = "An alert raise, alert resolve, or lock acquisition from a superseded attempt changes nothing and marks the attempt fenced, while the current attempt succeeds."
)]
[Deploys("add-numbers")]
public sealed class ExecutionFenceAlertsAndLocksSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<ExecutionFenceAlertsAndLocksSpec>>
{
    private ExecutionOperations Execution => Services.GetRequiredService<ExecutionOperations>();

    [Theory(DisplayName = "A superseded alert raise writes no alert, while the current attempt's raise lands")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Alert_raise(bool sameWorker)
    {
        var ct = TestContext.Current.CancellationToken;
        var (old, current) = await SupersedeAsync(sameWorker, ct);
        using var oldAttempt = old;
        using var currentAttempt = current;
        var dedupKey = Unique("fence-alert");

        await AssertFencedOutAsync(old, () =>
            old.Ctx.AlertAsync("stale", "stale msg", AlertSeverityCode.Warning, deduplicationKey: dedupKey)
        );

        var open = await Jobs.Alerts.ListAsync(new ListAlertsQuery(JobNamespace: TestNamespace), ct);
        Assert.Empty(open.Items);

        var raised = await current.Ctx.AlertAsync("live", "live msg", AlertSeverityCode.Warning, deduplicationKey: dedupKey);
        Assert.NotEqual(Guid.Empty, raised.Value);
        await AssertCompletionAcceptedAsync(current, ct);
    }

    [Theory(DisplayName = "A superseded alert resolve leaves the open alert intact, while the current attempt resolves it")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Alert_resolve(bool sameWorker)
    {
        var ct = TestContext.Current.CancellationToken;
        var (old, current) = await SupersedeAsync(sameWorker, ct);
        using var oldAttempt = old;
        using var currentAttempt = current;
        var dedupKey = Unique("fence-resolve");
        var raised = await current.Ctx.AlertAsync("open", "msg", AlertSeverityCode.Warning, deduplicationKey: dedupKey);

        await AssertFencedOutAsync(old, () => old.Ctx.ResolveAlertAsync(dedupKey, "stale"));

        var stillOpen = await Jobs.Alerts.GetAsync(raised, ct);
        Assert.NotNull(stillOpen);
        Assert.Null(stillOpen.ResolvedAtUtc);

        Assert.True(await current.Ctx.ResolveAlertAsync(dedupKey, "resolved"));
        Assert.NotNull((await Jobs.Alerts.GetAsync(raised, ct))!.ResolvedAtUtc);
        await AssertCompletionAcceptedAsync(current, ct);
    }

    [Theory(DisplayName = "A superseded lock acquire takes no lock, while the current attempt acquires it")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lock_acquire(bool sameWorker)
    {
        var ct = TestContext.Current.CancellationToken;
        var (old, current) = await SupersedeAsync(sameWorker, ct);
        using var oldAttempt = old;
        using var currentAttempt = current;
        var lockKey = Unique("fence-lock");

        await AssertFencedOutAsync(old, () => old.Ctx.RunWithLockAsync(lockKey, () => Task.CompletedTask));

        var ran = false;
        await current.Ctx.RunWithLockAsync(lockKey, () =>
        {
            ran = true;
            return Task.CompletedTask;
        });
        Assert.True(ran);
        await AssertCompletionAcceptedAsync(current, ct);
    }

    private async Task<(Attempt Old, Attempt Current)> SupersedeAsync(bool sameWorker, CancellationToken ct)
    {
        var worker = await ChaosSpecHelpers.WorkerIdAsync(Db, Runtime.RegisteredNamespaceIds[TestNamespace], ct);
        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3))),
            ct
        );

        var old = await ClaimAsync(enqueued, worker, ct);
        Assert.Equal(ControlAction.Applied, (await Jobs.CancelAsync(JobLookup.ById(enqueued.JobId), ct: ct)).Action);
        Assert.Equal(ControlAction.Applied, (await Jobs.RestartAsync(JobLookup.ById(enqueued.JobId), ct: ct)).Action);
        var nextWorker = sameWorker
            ? worker
            : (await WorkerTestOps.StartAsync(Services, TestNamespace, "test", null, "fence-host", "v1", null, null, 4245, 4, ct)).WorkerId;
        var current = await ClaimAsync(enqueued, nextWorker, ct);
        Assert.Equal(old.Claim.ExecutionNumber + 1, current.Claim.ExecutionNumber);
        return (old, current);
    }

    private Task<Attempt> ClaimAsync(EnqueueJobResponse job, int workerId, CancellationToken ct) =>
        Attempt.ClaimAsync(Services, TestNamespace, Runtime.RegisteredNamespaceIds[TestNamespace], "add-numbers", job, workerId, ct);

    private static async Task AssertFencedOutAsync(Attempt old, Func<Task> write)
    {
        await Assert.ThrowsAsync<ExecutionFencedException>(write);
        Assert.True(old.Ctx.Fenced);
        Assert.True(old.Ctx.CancellationToken.IsCancellationRequested);
    }

    private async Task AssertCompletionAcceptedAsync(Attempt current, CancellationToken ct)
    {
        var landed = await Execution.CompleteAsync(current.WorkerId, CompletionTestOps.Landing(current.Claim), ct);
        Assert.Equal(CompleteExecutionsAction.Completed, landed.Action);
    }
}
