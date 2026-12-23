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
    Contract = "Returns a job's succeeded steps with payloads up to a byte budget, its other step rows by name, and its reset count, and refuses a superseded attempt."
)]
[Deploys("add-numbers")]
public sealed class GetJobStepStateSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<GetJobStepStateSpec>>
{
    private ExecutionOperations Execution => Services.GetRequiredService<ExecutionOperations>();

    private Task<Attempt> ClaimAsync(EnqueueJobResponse job, int workerId, CancellationToken ct) =>
        Attempt.ClaimAsync(Services, TestNamespace, Runtime.RegisteredNamespaceIds[TestNamespace], "add-numbers", job, workerId, ct);

    [Fact(DisplayName = "Returns the succeeded steps with their payloads, names the other step rows, and omits other jobs' steps")]
    public async Task Returns_the_succeeded_steps_and_names_the_other_rows_of_the_target_job()
    {
        var ct = TestContext.Current.CancellationToken;
        var worker = await ChaosSpecHelpers.WorkerIdAsync(Db, Runtime.RegisteredNamespaceIds[TestNamespace], ct);
        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(1, 2))), ct);
        var other = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(3, 4))), ct);

        using var attempt = await ClaimAsync(job, worker, ct);
        using var otherAttempt = await ClaimAsync(other, worker, ct);

        var none = await Execution.GetJobStepStateAsync(attempt.Fence, RuntimeJobContext.MaxPreloadedStepBytes, ct);
        Assert.Empty(none.Steps);
        Assert.Empty(none.Stored);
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

        var state = await Execution.GetJobStepStateAsync(attempt.Fence, RuntimeJobContext.MaxPreloadedStepBytes, ct);
        var byName = state.Steps.ToDictionary(static s => s.StepName, StringComparer.Ordinal);

        Assert.Equal(0, state.ResetCount);
        Assert.Equal(["done-typed", "done-void"], byName.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["failed-step", "still-pending"], state.Stored.Order(StringComparer.Ordinal));
        Assert.Equal(JobPayloadFormat.Json.Id, byName["done-typed"].ResultFormatId);
        Assert.Equal("\"ok\"", Encoding.UTF8.GetString(byName["done-typed"].Result!));
        Assert.Equal((byte)0, byName["done-void"].ResultFormatId);
        Assert.Null(byName["done-void"].Result);
    }

    [Fact(DisplayName = "A result past the byte budget is named without its payload, and one that fits it exactly is kept")]
    public async Task A_result_past_the_byte_budget_is_named_without_its_payload()
    {
        var ct = TestContext.Current.CancellationToken;
        var worker = await ChaosSpecHelpers.WorkerIdAsync(Db, Runtime.RegisteredNamespaceIds[TestNamespace], ct);
        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(1, 2))), ct);
        using var attempt = await ClaimAsync(job, worker, ct);
        // A JSON string's payload is its characters plus two quotes: 32 bytes, 32 bytes and 102.
        var small = new string('x', 30);
        await attempt.Ctx.RunStepAsync("small-a", _ => Task.FromResult(small));
        await attempt.Ctx.RunStepAsync("large", _ => Task.FromResult(new string('x', 100)));
        await attempt.Ctx.RunStepAsync("small-b", _ => Task.FromResult(small));

        var both = await Execution.GetJobStepStateAsync(attempt.Fence, 64, ct);

        Assert.Equal(["small-a", "small-b"], both.Steps.Select(s => s.StepName).Order(StringComparer.Ordinal));
        Assert.All(both.Steps, s => Assert.Equal($"\"{small}\"", Encoding.UTF8.GetString(s.Result!)));
        Assert.Equal(["large"], both.Stored);

        // One byte less keeps whichever small result the read meets first.
        var one = await Execution.GetJobStepStateAsync(attempt.Fence, 63, ct);

        Assert.StartsWith("small-", Assert.Single(one.Steps).StepName, StringComparison.Ordinal);
        Assert.Equal(2, one.Stored.Count);
        Assert.Contains("large", one.Stored);
    }

    [Fact(DisplayName = "After a state reset the read answers the job's new reset count and only the steps recorded since")]
    public async Task Answers_the_reset_count_with_and_without_step_rows()
    {
        var ct = TestContext.Current.CancellationToken;
        var worker = await ChaosSpecHelpers.WorkerIdAsync(Db, Runtime.RegisteredNamespaceIds[TestNamespace], ct);
        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(1, 2))), ct);
        using var attempt = await ClaimAsync(job, worker, ct);
        await attempt.Ctx.RunStepAsync("before", _ => Task.CompletedTask);

        await attempt.Ctx.ResetStateAsync();

        var cleared = await Execution.GetJobStepStateAsync(attempt.Fence, RuntimeJobContext.MaxPreloadedStepBytes, ct);
        Assert.Empty(cleared.Steps);
        Assert.Equal(1, cleared.ResetCount);

        await attempt.Ctx.RunStepAsync("after", _ => Task.CompletedTask);

        var state = await Execution.GetJobStepStateAsync(attempt.Fence, RuntimeJobContext.MaxPreloadedStepBytes, ct);
        Assert.Equal("after", Assert.Single(state.Steps).StepName);
        Assert.Equal(1, state.ResetCount);
    }

    [Fact(DisplayName = "A superseded replayed attempt is fenced out before preloaded succeeded steps are returned")]
    public async Task Superseded_replayed_attempt_is_fenced_on_step_preload()
    {
        var ct = TestContext.Current.CancellationToken;
        var worker = await ChaosSpecHelpers.WorkerIdAsync(Db, Runtime.RegisteredNamespaceIds[TestNamespace], ct);
        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(1, 2))), ct);

        using (var first = await ClaimAsync(job, worker, ct))
        {
            Assert.Equal("v1", await first.Ctx.RunStepAsync("step-1", _ => Task.FromResult("v1")));
        }

        Assert.Equal(ControlAction.Applied, (await Jobs.CancelAsync(JobLookup.ById(job.JobId), ct: ct)).Action);
        Assert.Equal(ControlAction.Applied, (await Jobs.RestartAsync(JobLookup.ById(job.JobId), ct: ct)).Action);
        using var staleReplay = await ClaimAsync(job, worker, ct);
        Assert.Equal(2L, staleReplay.Claim.ExecutionNumber);

        Assert.Equal(ControlAction.Applied, (await Jobs.CancelAsync(JobLookup.ById(job.JobId), ct: ct)).Action);
        Assert.Equal(ControlAction.Applied, (await Jobs.RestartAsync(JobLookup.ById(job.JobId), ct: ct)).Action);
        using var current = await ClaimAsync(job, worker, ct);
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
