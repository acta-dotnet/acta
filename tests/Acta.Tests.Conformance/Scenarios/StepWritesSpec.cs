using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// Conformance for the writes a step treats as its own: an enqueue and a sequence number on its transaction,
/// through the step or through <see cref="IJobs"/>. The step has one connection, so it runs them in turn, and it waits
/// for one its body did not await before it records.
/// </summary>
[ConformanceSpec(
    "steps.writes",
    "A step runs its own writes in turn and waits for each",
    Area = "Steps",
    Contract = "The step runs enqueues and sequence calls in the body's flow in order, waits for them and commits earlier writes after a caught error."
)]
[Deploys("add-numbers", "job-step-transaction")]
public sealed class StepWritesSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<StepWritesSpec>>
{
    private const string ProbeTable = "acta_txn_step_writes";

    [Fact(
        DisplayName = "Enqueues and sequence numbers that a body runs side by side on the step's transaction are all stored with the step"
    )]
    public async Task Writes_side_by_side_are_all_stored()
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(StepTransactionProbes.WritesSideBySide, ct);

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));

        foreach (var letter in new[] { "a", "b", "c", "d" })
        {
            Assert.NotNull(await JobByKeyAsync($"{run.Marker}-{letter}", ct));
        }

        Assert.Equal(3, await Jobs.Sequences.NextAsync(run.Marker, ct));
    }

    [Fact(DisplayName = "An enqueue through IJobs on the step's transaction that the body did not await is stored with the step")]
    public async Task An_enqueue_the_body_did_not_await_is_stored()
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(StepTransactionProbes.EnqueueUnawaited, ct);

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));

        Assert.NotNull(await JobByKeyAsync(run.Marker, ct));
    }

    [Theory(DisplayName = "A body that catches a failed enqueue or sequence call commits the earlier number and the step result")]
    [InlineData(StepTransactionProbes.InvalidOptions)]
    [InlineData(StepTransactionProbes.InvalidExplicitOptions)]
    [InlineData(StepTransactionProbes.InvalidRequest)]
    [InlineData(StepTransactionProbes.InvalidBatch)]
    [InlineData(StepTransactionProbes.InvalidSequence)]
    [InlineData(StepTransactionProbes.InvalidExplicitSequence)]
    public async Task Caught_failure_commits_the_previous_number_and_the_step_result(string mode)
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(mode, ct);

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(run.Marker, await Jobs.GetStepResultOrDefaultAsync<string>(enqueued, StepTransactionProbes.Step, ct));
        Assert.Equal(2, await Jobs.Sequences.NextAsync(run.Marker, ct));
    }

    private async Task<(EnqueueJobResponse Enqueued, StepTransactionRun Run)> EnqueueAsync(string then, CancellationToken ct)
    {
        await using var connection = await Db.OpenConnectionAsync(ct);
        var table = await Fixture.EnsureBusinessProbeTableAsync(connection, Schema.SchemaName, ProbeTable);
        var run = new StepTransactionRun(table, Unique("marker"), then);
        return (await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-step-transaction", JobPayload.Json(run)), ct), run);
    }

    private async Task<JobEntity?> JobByKeyAsync(string idempotencyKey, CancellationToken ct) =>
        await Db.From<JobEntity>().Where(j => j.IdempotencyKey == idempotencyKey).SingleOrDefaultAsync(ct);
}
