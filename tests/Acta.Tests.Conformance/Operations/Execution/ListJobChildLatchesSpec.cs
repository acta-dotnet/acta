using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;
using Attempt = Acta.Tests.Conformance.Testing.ClaimedAttempt;

namespace Acta.Tests.Conformance.Operations.Execution;

/// <summary>Conformance for <c>ListJobChildLatches</c>, the preload read for settled child latches in group waits.</summary>
[ConformanceSpec(
    "list-job-child-latches.preload",
    "Settled child latches preload is fenced to the executing attempt",
    Area = "Execution",
    Contract = "Returns requested Set child latches under the attempt's fence, omits unrequested, pending, and foreign rows, and refuses superseded attempts."
)]
[Deploys("job-child-echo")]
public sealed class ListJobChildLatchesSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<ListJobChildLatchesSpec>>
{
    private ExecutionOperations Execution => Services.GetRequiredService<ExecutionOperations>();

    [Fact(DisplayName = "Returns settled child latches and omits pending latches, variables, signals, and other parents")]
    public async Task Returns_only_set_child_latches_of_the_target_parent()
    {
        var ct = TestContext.Current.CancellationToken;
        var worker = await ChaosSpecHelpers.WorkerIdAsync(Db, Runtime.RegisteredNamespaceIds[TestNamespace], ct);
        var parent = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-child-echo", JobPayload.Json(new ChildEcho(1))), ct);
        var otherParent = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "job-child-echo", JobPayload.Json(new ChildEcho(2))),
            ct
        );

        using var attempt = await Attempt.ClaimAsync(
            Services,
            TestNamespace,
            Runtime.RegisteredNamespaceIds[TestNamespace],
            "job-child-echo",
            parent,
            worker,
            ct
        );
        Assert.Empty((await Execution.ListJobChildLatchesAsync(attempt.Fence, [], ct)).Latches);
        await attempt.Ctx.SetVariableAsync("v", 1);
        var landedChild = await attempt.Ctx.EnqueueChildAsync("done", TestNamespace, "job-child-echo", JobPayload.Json(new ChildEcho(10)));
        var earlierChild = await attempt.Ctx.EnqueueChildAsync(
            "earlier-group",
            TestNamespace,
            "job-child-echo",
            JobPayload.Json(new ChildEcho(15))
        );
        var pendingChild = await attempt.Ctx.EnqueueChildAsync(
            "pending",
            TestNamespace,
            "job-child-echo",
            JobPayload.Json(new ChildEcho(20))
        );
        var foreignChild = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "job-child-echo", JobPayload.Json(new ChildEcho(30)), ParentJobId: otherParent.JobId),
            ct
        );

        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(landedChild, ct));
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(earlierChild, ct));
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(foreignChild, ct));
        await Assert.ThrowsAsync<SignalSuspendSignal>(() => attempt.Ctx.WaitChildAsync(pendingChild));

        // Passing only the current group's latch names returns settled matches from this group and omits unrelated
        // earlier settled latches as well as pending latches, variables, and other parents' latches.
        var requestedNames = new[] { RaiseChildLatch.Name(landedChild.JobRef.Value), RaiseChildLatch.Name(pendingChild.JobRef.Value) };
        var listed = (await Execution.ListJobChildLatchesAsync(attempt.Fence, requestedNames, ct)).Latches;
        var latch = Assert.Single(listed);

        Assert.Equal(RaiseChildLatch.Name(landedChild.JobRef.Value), latch.CheckpointName);
        Assert.Equal(JobPayloadFormat.Json.Id, latch.ValueFormatId);
        Assert.NotNull(latch.Value);
        var (status, _, _) = ChildOutcomeEnvelope.Parse(latch.Value);
        Assert.Equal(JobStatusCode.Succeeded, status);

        // Requesting only pending or absent names returns empty while preserving the execution fence.
        Assert.Empty(
            (await Execution.ListJobChildLatchesAsync(attempt.Fence, [RaiseChildLatch.Name(pendingChild.JobRef.Value)], ct)).Latches
        );
    }

    [Fact(DisplayName = "A superseded replayed attempt is fenced out before preloaded child latches are returned")]
    public async Task Superseded_replayed_attempt_is_fenced_on_child_latch_preload()
    {
        var ct = TestContext.Current.CancellationToken;
        var worker = await ChaosSpecHelpers.WorkerIdAsync(Db, Runtime.RegisteredNamespaceIds[TestNamespace], ct);
        var parent = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-child-echo", JobPayload.Json(new ChildEcho(1))), ct);

        EnqueueJobResponse child1;
        EnqueueJobResponse child2;
        using (
            var first = await Attempt.ClaimAsync(
                Services,
                TestNamespace,
                Runtime.RegisteredNamespaceIds[TestNamespace],
                "job-child-echo",
                parent,
                worker,
                ct
            )
        )
        {
            child1 = await first.Ctx.EnqueueChildAsync("c1", TestNamespace, "job-child-echo", JobPayload.Json(new ChildEcho(10)));
            child2 = await first.Ctx.EnqueueChildAsync("c2", TestNamespace, "job-child-echo", JobPayload.Json(new ChildEcho(20)));
        }

        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(child1, ct));
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(child2, ct));

        Assert.Equal(ControlAction.Applied, (await Jobs.CancelAsync(JobLookup.ById(parent.JobId), ct: ct)).Action);
        Assert.Equal(ControlAction.Applied, (await Jobs.RestartAsync(JobLookup.ById(parent.JobId), ct: ct)).Action);
        using var staleReplay = await Attempt.ClaimAsync(
            Services,
            TestNamespace,
            Runtime.RegisteredNamespaceIds[TestNamespace],
            "job-child-echo",
            parent,
            worker,
            ct
        );
        Assert.Equal(2L, staleReplay.Claim.ExecutionNumber);

        Assert.Equal(ControlAction.Applied, (await Jobs.CancelAsync(JobLookup.ById(parent.JobId), ct: ct)).Action);
        Assert.Equal(ControlAction.Applied, (await Jobs.RestartAsync(JobLookup.ById(parent.JobId), ct: ct)).Action);
        using var current = await Attempt.ClaimAsync(
            Services,
            TestNamespace,
            Runtime.RegisteredNamespaceIds[TestNamespace],
            "job-child-echo",
            parent,
            worker,
            ct
        );
        Assert.Equal(3L, current.Claim.ExecutionNumber);

        await Assert.ThrowsAsync<ExecutionFencedException>(() => staleReplay.Ctx.WaitChildrenAsync([child1, child2]));
        Assert.True(staleReplay.Ctx.Fenced);
        Assert.True(staleReplay.Ctx.CancellationToken.IsCancellationRequested);

        var outcomes = await current.Ctx.WaitChildrenAsync([child1, child2]);
        Assert.Equal(2, outcomes.Children.Count);
        Assert.True(outcomes.Succeeded);
    }
}
