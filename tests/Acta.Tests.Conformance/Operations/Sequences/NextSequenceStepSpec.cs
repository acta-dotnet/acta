using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Sequences;

/// <summary>
/// Conformance for a number taken in a step (<see cref="StepContext.NextSequenceAsync"/>): the number and the
/// step's record are stored together or not at all, so a replay answers the recorded number and an attempt that stored
/// nothing leaves no gap. The probe's sequence is named by the marker of its run.
/// </summary>
[ConformanceSpec(
    "next-sequence.step",
    "A number taken in a step is stored with the step's record",
    Area = "Sequences",
    Contract = "A replayed step answers the number it recorded, and a body that throws or an attempt that lost its job gives its number back."
)]
[Deploys("job-step-transaction")]
public sealed class NextSequenceStepSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<NextSequenceStepSpec>>
{
    [Fact(DisplayName = "A step whose body only takes a number stores it, and the replay answers that number without a second take")]
    public async Task A_replay_answers_the_recorded_number()
    {
        var ct = TestContext.Current.CancellationToken;
        var (job, name) = await EnqueueAsync(StepTransactionProbes.TakeNumber, ct);

        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(job, ct));
        Assert.Equal(2, await Jobs.Sequences.NextAsync(name, ct));

        Assert.Equal(ControlAction.Applied, (await Jobs.RaiseSignalAsync(job, "proceed", JobPayload.None, ct: ct)).Action);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(job, ct));

        Assert.Equal("1", await Jobs.GetResultAsync<string>(job, ct));
        Assert.Equal(3, await Jobs.Sequences.NextAsync(name, ct));
    }

    [Fact(DisplayName = "A body that throws after its take gives the number back, and the retry takes it")]
    public async Task A_body_that_throws_gives_the_number_back()
    {
        var ct = TestContext.Current.CancellationToken;
        var (job, name) = await EnqueueAsync(StepTransactionProbes.TakeNumberThrowOnce, ct);

        Assert.Equal(RunOnceStatus.Retrying, await Runtime.RunOnceAsync(job, ct));
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(job, ct));

        Assert.Equal("1", await Jobs.GetResultAsync<string>(job, ct));
        Assert.Equal(2, await Jobs.Sequences.NextAsync(name, ct));
    }

    [Fact(DisplayName = "After the first ask a take off the step's transaction is refused and names the call to use")]
    public async Task A_take_apart_from_the_step_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var (job, name) = await EnqueueAsync(StepTransactionProbes.TakeNumberApart, ct);

        Assert.Equal(RunOnceStatus.Retrying, await Runtime.RunOnceAsync(job, ct));

        var failed = await ReadLatestEventAsync(job.JobId, EventCode.JobExecutionFailed, ct);
        Assert.Contains("step.NextSequenceAsync", failed.EventMessage, StringComparison.Ordinal);
        Assert.Equal(1, await Jobs.Sequences.NextAsync(name, ct));
    }

    [Fact(DisplayName = "An attempt that lost its job with a number taken gives it back to the attempt that waits for it")]
    public async Task An_attempt_that_lost_its_job_gives_the_number_back()
    {
        Assert.SkipWhen(
            Db.Provider == DbProvider.Sqlite,
            "SQLite runs one writer at a time, so nothing takes the job while the body holds the write lock."
        );
        var ct = TestContext.Current.CancellationToken;
        var (job, name) = await EnqueueAsync(StepTransactionProbes.TakeNumberHoldOnce, ct);
        var lost = Runtime.RunOnceAsync(job, ct);
        await StepTransactionProbes.Holding(job.JobId).WaitAsync(SpecWaits.Gate, ct);

        await ChaosSpecHelpers.ExpireLeaseAsync(Db, job.JobId, ct);
        Assert.Equal(1, await ChaosSpecHelpers.ReclaimAsync(Services, Runtime.RegisteredNamespaceIds[TestNamespace], ct));
        var second = Runtime.RunOnceAsync(job, ct);
        var wait = Db.Provider == DbProvider.SqlServer ? LockWait.ApplicationLock : LockWait.Row;
        await LockWaitProbe.WaitAsync(Db, "sequence_name", wait, second, ct);

        StepTransactionProbes.Release(job.JobId);
        await Record.ExceptionAsync(() => lost.WaitAsync(SpecWaits.Gate, ct));

        Assert.Equal(RunOnceStatus.Succeeded, await second.WaitAsync(SpecWaits.Gate, ct));
        Assert.Equal("1", await Jobs.GetResultAsync<string>(job, ct));
        Assert.Equal(2, await Jobs.Sequences.NextAsync(name, ct));
    }

    [Fact(DisplayName = "An operator's facade answers the same counters")]
    public async Task As_shares_the_counters()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = Unique("invoice");

        Assert.Equal(1, await Jobs.Sequences.NextAsync(name, ct));
        Assert.Equal(2, await Jobs.As("alice").Sequences.NextAsync(name, ct));
    }

    private async Task<(EnqueueJobResponse Job, string Sequence)> EnqueueAsync(string then, CancellationToken ct)
    {
        var name = Unique("invoice");
        var run = new StepTransactionRun(Table: "", name, then);
        return (await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-step-transaction", JobPayload.Json(run)), ct), name);
    }
}
