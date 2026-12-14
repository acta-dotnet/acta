using System.Text;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;
using Attempt = Acta.Tests.Conformance.Testing.ClaimedAttempt;

namespace Acta.Tests.Conformance.Operations.Execution;

/// <summary>Conformance for <c>GetJobStepState</c>, the read a later execution replays its steps from.</summary>
[ConformanceSpec(
    "get-job-step-state.preload",
    "The step state read is fenced to the executing attempt",
    Area = "Execution",
    Contract = "Returns every step row of the job, a succeeded one with its payload, and the job's reset count under the attempt's fence, and refuses a superseded attempt."
)]
[Deploys("add-numbers")]
public sealed class GetJobStepStateSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<GetJobStepStateSpec>>
{
    private ExecutionOperations Execution => Services.GetRequiredService<ExecutionOperations>();

    [Fact(DisplayName = "Returns every step row of the job, the succeeded ones with their payloads, and omits other jobs' steps")]
    public async Task Returns_every_step_row_of_the_target_job()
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

        var none = await Execution.GetJobStepStateAsync(attempt.Fence, ct);
        Assert.Empty(none.Steps);
        Assert.Equal(0, none.ResetCount);
        Assert.Equal("ok", await attempt.Ctx.RunStepAsync("done-typed", _ => Task.FromResult("ok")));
        await attempt.Ctx.RunStepAsync("done-void", _ => Task.CompletedTask);
        await Execution.StartJobStepAsync(attempt.Fence, "still-pending", atMostOnce: false, ct);
        var failStart = await Execution.StartJobStepAsync(attempt.Fence, "failed-step", atMostOnce: true, ct);
        await Execution.RecordJobStepAsync(
            new RecordJobStepCommand(attempt.Fence, "failed-step", Succeeded: false, 0, null, "boom", failStart.Version),
            ct
        );
        Assert.Equal("foreign", await otherAttempt.Ctx.RunStepAsync("done-typed", _ => Task.FromResult("foreign")));

        var state = await Execution.GetJobStepStateAsync(attempt.Fence, ct);
        var byName = state.Steps.ToDictionary(static s => s.StepName, StringComparer.Ordinal);

        Assert.Equal(0, state.ResetCount);
        Assert.Equal(["done-typed", "done-void", "failed-step", "still-pending"], byName.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(StepStatusCode.Succeeded, byName["done-typed"].Status);
        Assert.Equal(JobPayloadFormat.Json.Id, byName["done-typed"].ResultFormatId);
        Assert.Equal("\"ok\"", Encoding.UTF8.GetString(byName["done-typed"].Result!));
        Assert.Equal(StepStatusCode.Succeeded, byName["done-void"].Status);
        Assert.Equal((byte)0, byName["done-void"].ResultFormatId);
        Assert.Null(byName["done-void"].Result);
        Assert.Equal(StepStatusCode.Pending, byName["still-pending"].Status);
        Assert.Equal(StepStatusCode.Failed, byName["failed-step"].Status);
        Assert.Null(byName["failed-step"].Result);
    }

    [Fact(DisplayName = "After a state reset the read answers the job's new reset count and only the steps recorded since")]
    public async Task Answers_the_reset_count_with_and_without_step_rows()
    {
        var ct = TestContext.Current.CancellationToken;
        var worker = await ChaosSpecHelpers.WorkerIdAsync(Db, Runtime.RegisteredNamespaceIds[TestNamespace], ct);
        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(1, 2))), ct);
        using var attempt = await Attempt.ClaimAsync(
            Services,
            TestNamespace,
            Runtime.RegisteredNamespaceIds[TestNamespace],
            "add-numbers",
            job,
            worker,
            ct
        );
        await attempt.Ctx.RunStepAsync("before", _ => Task.CompletedTask);

        await attempt.Ctx.ResetStateAsync();

        var cleared = await Execution.GetJobStepStateAsync(attempt.Fence, ct);
        Assert.Empty(cleared.Steps);
        Assert.Equal(1, cleared.ResetCount);

        await attempt.Ctx.RunStepAsync("after", _ => Task.CompletedTask);

        var state = await Execution.GetJobStepStateAsync(attempt.Fence, ct);
        Assert.Equal("after", Assert.Single(state.Steps).StepName);
        Assert.Equal(1, state.ResetCount);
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
