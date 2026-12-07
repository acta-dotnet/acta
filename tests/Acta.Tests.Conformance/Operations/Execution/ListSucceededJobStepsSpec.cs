using System.Text;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;
using Attempt = Acta.Tests.Conformance.Testing.ClaimedAttempt;

namespace Acta.Tests.Conformance.Operations.Execution;

/// <summary>Conformance for <c>ListSucceededJobSteps</c>, the replay preload read for completed steps.</summary>
[ConformanceSpec(
    "list-succeeded-job-steps.preload",
    "Succeeded steps preload is fenced to the executing attempt",
    Area = "Execution",
    Contract = "Returns Succeeded steps of the job with payloads while the attempt holds its fence, omits non-succeeded and foreign steps, and refuses superseded attempts."
)]
[Deploys("add-numbers")]
public sealed class ListSucceededJobStepsSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<ListSucceededJobStepsSpec>>
{
    private ExecutionOperations Execution => Services.GetRequiredService<ExecutionOperations>();

    [Fact(DisplayName = "Returns succeeded steps with their payloads and omits pending, failed, and other jobs' steps")]
    public async Task Returns_only_succeeded_steps_of_the_target_job()
    {
        var ct = TestContext.Current.CancellationToken;
        var worker = await ChaosSpecHelpers.WorkerIdAsync(Db, Runtime.RegisteredNamespaceIds[TestNamespace], ct);
        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(1, 2))), ct);
        var other = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(3, 4))), ct);

        using var attempt = await Attempt.ClaimAsync(
            Services,
            TestNamespace,
            Runtime.RegisteredNamespaceIds[TestNamespace],
            "add-numbers",
            job,
            worker,
            ct
        );
        using var otherAttempt = await Attempt.ClaimAsync(
            Services,
            TestNamespace,
            Runtime.RegisteredNamespaceIds[TestNamespace],
            "add-numbers",
            other,
            worker,
            ct
        );

        Assert.Empty((await Execution.ListSucceededJobStepsAsync(attempt.Fence, ct)).Steps);
        Assert.Equal("ok", await attempt.Ctx.RunStepAsync("done-typed", _ => Task.FromResult("ok")));
        await attempt.Ctx.RunStepAsync("done-void", _ => Task.CompletedTask);
        await Execution.StartJobStepAsync(attempt.Fence, "still-pending", atMostOnce: false, ct);
        var failStart = await Execution.StartJobStepAsync(attempt.Fence, "failed-step", atMostOnce: true, ct);
        await Execution.CompleteJobStepAsync(
            new CompleteJobStepCommand(attempt.Fence, "failed-step", Succeeded: false, 0, null, "boom", failStart.Version),
            ct
        );
        Assert.Equal("foreign", await otherAttempt.Ctx.RunStepAsync("done-typed", _ => Task.FromResult("foreign")));

        var listed = (await Execution.ListSucceededJobStepsAsync(attempt.Fence, ct)).Steps;
        var byName = listed.ToDictionary(static s => s.StepName, StringComparer.Ordinal);

        Assert.Equal(2, byName.Count);
        Assert.Equal(JobPayloadFormat.Json.Id, byName["done-typed"].ResultFormatId);
        Assert.Equal("\"ok\"", Encoding.UTF8.GetString(byName["done-typed"].Result!));
        Assert.Equal((byte)0, byName["done-void"].ResultFormatId);
        Assert.Null(byName["done-void"].Result);
    }

    [Fact(DisplayName = "A superseded replayed attempt is fenced out before preloaded succeeded steps are returned")]
    public async Task Superseded_replayed_attempt_is_fenced_on_step_preload()
    {
        var ct = TestContext.Current.CancellationToken;
        var worker = await ChaosSpecHelpers.WorkerIdAsync(Db, Runtime.RegisteredNamespaceIds[TestNamespace], ct);
        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(1, 2))), ct);

        using (
            var first = await Attempt.ClaimAsync(
                Services,
                TestNamespace,
                Runtime.RegisteredNamespaceIds[TestNamespace],
                "add-numbers",
                job,
                worker,
                ct
            )
        )
        {
            Assert.Equal("v1", await first.Ctx.RunStepAsync("step-1", _ => Task.FromResult("v1")));
        }

        Assert.Equal(ControlAction.Applied, (await Jobs.CancelAsync(JobLookup.ById(job.JobId), ct: ct)).Action);
        Assert.Equal(ControlAction.Applied, (await Jobs.RestartAsync(JobLookup.ById(job.JobId), ct: ct)).Action);
        using var staleReplay = await Attempt.ClaimAsync(
            Services,
            TestNamespace,
            Runtime.RegisteredNamespaceIds[TestNamespace],
            "add-numbers",
            job,
            worker,
            ct
        );
        Assert.Equal(2L, staleReplay.Claim.ExecutionNumber);

        Assert.Equal(ControlAction.Applied, (await Jobs.CancelAsync(JobLookup.ById(job.JobId), ct: ct)).Action);
        Assert.Equal(ControlAction.Applied, (await Jobs.RestartAsync(JobLookup.ById(job.JobId), ct: ct)).Action);
        using var current = await Attempt.ClaimAsync(
            Services,
            TestNamespace,
            Runtime.RegisteredNamespaceIds[TestNamespace],
            "add-numbers",
            job,
            worker,
            ct
        );
        Assert.Equal(3L, current.Claim.ExecutionNumber);

        var bodyRan = false;
        await Assert.ThrowsAsync<ExecutionFencedException>(() => staleReplay.Ctx.RunStepAsync("step-1", _ =>
            {
                bodyRan = true;
                return Task.FromResult("stale");
            }));
        Assert.False(bodyRan);
        Assert.True(staleReplay.Ctx.Fenced);
        Assert.True(staleReplay.Ctx.CancellationToken.IsCancellationRequested);

        Assert.Equal("v1", await current.Ctx.RunStepAsync("step-1", _ => Task.FromResult("unexpected")));
    }
}
