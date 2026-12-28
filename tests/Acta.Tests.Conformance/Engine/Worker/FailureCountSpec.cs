using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Engine.Worker;

/// <summary>Conformance for <c>ctx.FailureCount</c>: the count the claim read, before this execution's own outcome.</summary>
[ConformanceSpec(
    "job-context.failure-count",
    "ctx.FailureCount is the retry budget spent before this execution",
    Area = "Execution",
    Contract = "ctx.FailureCount counts the failures charged before the running execution: a failure adds one, a reschedule adds none, and a restart sets it back to zero."
)]
[Deploys("failure-count")]
public sealed class FailureCountSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<FailureCountSpec>>
{
    [Fact(DisplayName = "ctx.FailureCount rises with each failure, stands still over a reschedule, and is zero after a restart")]
    public async Task Failure_count_follows_the_spent_budget()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "failure-count", JobPayload.None), ct);

        Assert.Equal(RunOnceStatus.Rescheduled, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(RunOnceStatus.Retrying, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(RunOnceStatus.Rescheduled, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(RunOnceStatus.Retrying, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));

        Assert.Equal(ControlAction.Applied, (await Jobs.RestartAsync(enqueued, ct: ct)).Action);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));

        Assert.Equal([0, 0, 1, 1, 2, 0], Enumerable.Range(1, 6).Select(execution => FailureCountProbe.Reads[(enqueued.JobId, execution)]));
    }
}
