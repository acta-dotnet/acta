using System.Text;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// Conformance for <c>checkpoints.execution_number</c>: the execution of the checkpoint's own job that wrote the row's
/// current state, and null after a write from outside the job's executions. Variables, timers and waits are written by an
/// execution; a raise, a child's landing on its parent's latch, and a restart that takes the landing back are not, and each
/// clears the number an execution left.
/// </summary>
[ConformanceSpec(
    "checkpoints.execution-number",
    "A checkpoint names the execution of its job that wrote it, or none",
    Area = "Execution",
    Contract = "A variable, timer or wait write records its execution, and a raise, a child's landing or a restart writes none, also over a row an execution wrote."
)]
[Deploys("add-numbers", "job-child-echo", "job-parent-one")]
public sealed class CheckpointExecutionNumberSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<CheckpointExecutionNumberSpec>>
{
    private static readonly byte[] Value = Encoding.UTF8.GetBytes("1");

    private ExecutionOperations Execution => Services.GetRequiredService<ExecutionOperations>();

    private SignalsOperations Signals => Services.GetRequiredService<SignalsOperations>();

    [Fact(DisplayName = "A variable records the execution that last set it, and a get-or-set that finds it writes nothing")]
    public async Task Variables_record_the_setting_execution()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueAsync(ct);
        var first = await ExecutionFenceStaging.ExecutingAsync(Db, enqueued.JobId, ct, executionNumber: 1);
        await AccessAsync(AccessJobCheckpointAction.Set, first, "counter", ct);
        await AccessAsync(AccessJobCheckpointAction.GetOrSet, first, "seed", ct);
        Assert.Equal(1, await ExecutionNumberAsync(enqueued.JobId, CheckpointKindCode.Variable, "counter", ct));

        var second = await ExecutionFenceStaging.ExecutingAsync(Db, enqueued.JobId, ct, executionNumber: 2);
        await AccessAsync(AccessJobCheckpointAction.Set, second, "counter", ct);
        await AccessAsync(AccessJobCheckpointAction.GetOrSet, second, "seed", ct);

        Assert.Equal(2, await ExecutionNumberAsync(enqueued.JobId, CheckpointKindCode.Variable, "counter", ct));
        Assert.Equal(1, await ExecutionNumberAsync(enqueued.JobId, CheckpointKindCode.Variable, "seed", ct));
        var listed = (await Jobs.ListCheckpointsAsync(new ListJobCheckpointsQuery(enqueued), ct)).Items;
        Assert.Equal(2, Assert.Single(listed, c => c.Name == "counter").ExecutionNumber);
    }

    [Fact(DisplayName = "A timer records the execution that armed it, then the one that consumed it")]
    public async Task Timers_record_the_arming_then_the_consuming_execution()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueAsync(ct);
        var first = await ExecutionFenceStaging.ExecutingAsync(Db, enqueued.JobId, ct, executionNumber: 1);
        var armed = await Execution.ArmOrConsumeJobSleepTimerAsync(new ArmOrConsumeJobSleepTimerCommand(first, "nap", 600, null), ct);
        Assert.Equal(ArmOrConsumeJobSleepTimerOutcomeCode.Suspend, armed.Outcome);
        Assert.Equal(1, await ExecutionNumberAsync(enqueued.JobId, CheckpointKindCode.Timer, "nap", ct));

        await MakeDueAsync(enqueued.JobId, CheckpointKindCode.Timer, "nap", ct);
        var second = await ExecutionFenceStaging.ExecutingAsync(Db, enqueued.JobId, ct, executionNumber: 2);
        var consumed = await Execution.ArmOrConsumeJobSleepTimerAsync(new ArmOrConsumeJobSleepTimerCommand(second, "nap", 600, null), ct);

        Assert.Equal(ArmOrConsumeJobSleepTimerOutcomeCode.Continue, consumed.Outcome);
        Assert.Equal(2, await ExecutionNumberAsync(enqueued.JobId, CheckpointKindCode.Timer, "nap", ct));
    }

    [Fact(DisplayName = "A wait records the execution that armed or expired it, and a raise over it records none")]
    public async Task Waits_record_their_execution_and_a_raise_clears_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueAsync(ct);
        var first = await ExecutionFenceStaging.ExecutingAsync(Db, enqueued.JobId, ct, executionNumber: 1);
        await Signals.WaitJobSignalAsync(first, CheckpointKindCode.Signal, "approval", null, null, ct);
        await Signals.WaitJobSignalAsync(first, CheckpointKindCode.Signal, "deadline", 60, null, ct);
        Assert.Equal(1, await ExecutionNumberAsync(enqueued.JobId, CheckpointKindCode.Signal, "approval", ct));

        Assert.Equal(ControlAction.Applied, (await Jobs.RaiseSignalAsync(enqueued, "approval", JobPayload.None, ct: ct)).Action);
        Assert.Null(await ExecutionNumberAsync(enqueued.JobId, CheckpointKindCode.Signal, "approval", ct));

        await MakeDueAsync(enqueued.JobId, CheckpointKindCode.Signal, "deadline", ct);
        var second = await ExecutionFenceStaging.ExecutingAsync(Db, enqueued.JobId, ct, executionNumber: 2);
        var expired = await Signals.WaitJobSignalAsync(second, CheckpointKindCode.Signal, "deadline", 60, null, ct);

        Assert.Equal(WaitJobSignalOutcomeCode.TimedOut, expired.Outcome);
        Assert.Equal(2, await ExecutionNumberAsync(enqueued.JobId, CheckpointKindCode.Signal, "deadline", ct));
    }

    [Fact(DisplayName = "A child's landing writes no execution over the latch its parent's execution armed, nor does a restart of it")]
    public async Task Child_landing_and_restart_write_no_execution()
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-parent-one", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));
        var waiting = (await ReadJobAsync(parent.JobId, ct)).ExecutionNumber;
        var child = Assert.Single(await Db.From<JobEntity>().Where(j => j.ParentJobId == parent.JobId).ToListAsync(ct));
        var latch = RaiseChildLatch.Name(child.JobRef);
        Assert.Equal(waiting, await ExecutionNumberAsync(parent.JobId, CheckpointKindCode.Child, latch, ct));

        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(child.Id, ct));
        Assert.Equal(CheckpointStatusCode.Set, (await CheckpointAsync(parent.JobId, CheckpointKindCode.Child, latch, ct)).Status);
        Assert.Null(await ExecutionNumberAsync(parent.JobId, CheckpointKindCode.Child, latch, ct));

        await CheckpointExecutionStaging.CreditAsync(Db, parent.JobId, CheckpointKindCode.Child, ct);
        Assert.Equal(ControlAction.Applied, (await Jobs.RestartAsync(new JobRef(child.JobRef), ct: ct)).Action);

        Assert.Equal(CheckpointStatusCode.Pending, (await CheckpointAsync(parent.JobId, CheckpointKindCode.Child, latch, ct)).Status);
        Assert.Null(await ExecutionNumberAsync(parent.JobId, CheckpointKindCode.Child, latch, ct));
    }

    private Task<EnqueueJobResponse> EnqueueAsync(CancellationToken ct) =>
        Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3))), ct);

    private Task<AccessJobCheckpointResponse> AccessAsync(
        AccessJobCheckpointAction action,
        ExecutionFence fence,
        string name,
        CancellationToken ct
    ) =>
        Execution.AccessJobCheckpointAsync(
            new AccessJobCheckpointCommand(action, fence, CheckpointKindCode.Variable, name, JobPayloadFormat.Json.Id, Value),
            ct
        );

    private async Task MakeDueAsync(long jobId, CheckpointKindCode kind, string name, CancellationToken ct)
    {
        var past = DateTime.UtcNow.AddMinutes(-5);
        Assert.Equal(
            1,
            await Db.From<CheckpointEntity>()
                .Where(c => c.JobId == jobId && c.Kind == kind && c.CheckpointName == name)
                .UpdateOnlyAsync(() => new CheckpointEntity { DueAtUtc = past }, ct)
        );
    }

    private async Task<CheckpointEntity> CheckpointAsync(long jobId, CheckpointKindCode kind, string name, CancellationToken ct) =>
        Assert.Single(
            await Db.From<CheckpointEntity>().Where(c => c.JobId == jobId && c.Kind == kind && c.CheckpointName == name).ToListAsync(ct)
        );

    private async Task<long?> ExecutionNumberAsync(long jobId, CheckpointKindCode kind, string name, CancellationToken ct) =>
        (await CheckpointAsync(jobId, kind, name, ct)).ExecutionNumber;
}
