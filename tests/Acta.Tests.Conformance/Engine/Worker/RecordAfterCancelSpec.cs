using System.Text;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Engine.Worker;

/// <summary>
/// Conformance for what is recorded when an attempt is cancelled while a step body or a variable factory runs. The
/// body or factory has returned, so its result is a fact, and the attempt still holds the job: the result is recorded.
/// </summary>
[ConformanceSpec(
    "execution.record-after-cancel",
    "What a body returned is recorded though its attempt was cancelled",
    Area = "Execution",
    Contract = "A returned step body and a returned variable factory are recorded while the attempt holds the job, though it was cancelled meanwhile."
)]
[Deploys("add-numbers")]
public sealed class RecordAfterCancelSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<RecordAfterCancelSpec>>
{
    [Fact(DisplayName = "A step whose body returns after its attempt was cancelled is recorded as succeeded")]
    public async Task Step_record_after_cancel()
    {
        var ct = TestContext.Current.CancellationToken;
        using var attempt = await ClaimAsync(ct);

        var charged = await attempt.Ctx.RunStepAsync(
            "charge",
            step =>
            {
                attempt.Entry.Cancel();
                return Task.FromResult(42);
            },
            step => step.AtMostOnce()
        );

        Assert.Equal(42, charged);
        Assert.True(attempt.Ctx.CancellationToken.IsCancellationRequested);
        var row = Assert.Single(
            await Db.From<StepEntity>().Where(s => s.JobId == attempt.Claim.JobId && s.StepName == "charge").ToListAsync(ct)
        );
        Assert.Equal(StepStatusCode.Succeeded, row.Status);
    }

    [Fact(DisplayName = "A variable whose factory returns after its attempt was cancelled is stored")]
    public async Task Variable_store_after_cancel()
    {
        var ct = TestContext.Current.CancellationToken;
        using var attempt = await ClaimAsync(ct);

        var quote = await attempt.Ctx.GetOrSetVariableAsync("quote", () =>
        {
            attempt.Entry.Cancel();
            return 42;
        });

        Assert.Equal(42, quote);
        Assert.True(attempt.Ctx.CancellationToken.IsCancellationRequested);
        var stored = await CheckpointAccess.GetAsync(
            Services.GetRequiredService<ExecutionOperations>(),
            new ExecutionFence(attempt.Claim.JobId, 0, 0),
            CheckpointKindCode.Variable,
            "quote",
            ct
        );
        Assert.Equal("42", Encoding.UTF8.GetString(stored!.Value));
    }

    private async Task<ClaimedAttempt> ClaimAsync(CancellationToken ct)
    {
        var namespaceId = Runtime.RegisteredNamespaceIds[TestNamespace];
        var worker = await ChaosSpecHelpers.WorkerIdAsync(Db, namespaceId, ct);
        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3))),
            ct
        );
        return await ClaimedAttempt.ClaimAsync(Services, TestNamespace, namespaceId, "add-numbers", enqueued, worker, ct);
    }
}
