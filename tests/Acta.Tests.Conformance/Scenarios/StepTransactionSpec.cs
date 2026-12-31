using System.Globalization;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// Conformance for a step's transaction: <c>ctx.RunStepAsync</c> commits what its body writes on the step's transaction
/// together with the step's record. Each fact runs the probe body against a business table of the suite's own and reads
/// which of the business row, the step's record and a job enqueued inside were stored.
/// </summary>
[ConformanceSpec(
    "steps.transaction",
    "A step commits writes on its transaction with its success",
    Area = "Steps",
    Contract = "A step commits its writes with its success, leaves earlier enqueues and stored starts in place on rollback, and ends the attempt on a lost commit answer."
)]
[Deploys("add-numbers", "job-step-transaction", "job-step-transaction-unserializable")]
public sealed class StepTransactionSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<StepTransactionSpec>>
{
    private const string ProbeTable = "acta_txn_step";

    private readonly RecordingWakeup _wakeups = new();
    private StoreFaultPlan _faults = null!;

    protected override void ConfigureServices(IServiceCollection services, string testNamespace)
    {
        // Registered ahead of AddActa's TryAddSingleton, so the step's wake is published through the recorder.
        services.AddSingleton<IWorkerWakeup>(_wakeups);
        base.ConfigureServices(services, testNamespace);
        _faults = services.AddStoreFaultInjection();
    }

    [Fact(DisplayName = "The body's write and the step's record are stored together, and the step returns the body's result")]
    public async Task Body_write_and_record_are_stored_together()
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(then: "", ct);

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));

        Assert.Equal(1, await CountMarkersAsync(run, ct));
        var step = Assert.Single(await ReadStepsAsync(enqueued.JobId, ct));
        Assert.Equal((StepTransactionProbes.Step, StepStatus.Succeeded), (step.StepName, step.Status));
        Assert.NotNull(step.Result);
        Assert.Equal(run.Marker, await Jobs.GetResultAsync<string>(enqueued, ct));
    }

    [Fact(
        DisplayName = "A body that throws leaves no row, no enqueued job and no record, and the retry stores all three under the same key"
    )]
    public async Task Throwing_body_leaves_nothing_and_the_retry_stores_all()
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(StepTransactionProbes.EnqueueThrowOnce, ct);

        Assert.Equal(RunOnceStatus.Retrying, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(0, await CountMarkersAsync(run, ct));
        Assert.Null(await JobByKeyAsync(run.Marker, ct));
        Assert.Empty(await ReadStepsAsync(enqueued.JobId, ct));

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(1, await CountMarkersAsync(run, ct));
        Assert.NotNull(await JobByKeyAsync(run.Marker, ct));
        Assert.Equal(StepStatus.Succeeded, Assert.Single(await ReadStepsAsync(enqueued.JobId, ct)).Status);

        // An effect outside the transaction carries this key, so both runs of the body must read one value.
        var keys = StepTransactionProbes.KeysOf(enqueued.JobId);
        Assert.Equal(2, keys.Count);
        Assert.Single(keys.Distinct(StringComparer.Ordinal));
    }

    [Fact(DisplayName = "An enqueue before the first ask stands when the step's own write rolls back")]
    public async Task Earlier_enqueue_stands_when_the_commit_fails()
    {
        var ct = TestContext.Current.CancellationToken;
        var (job, run) = await EnqueueAsync(StepTransactionProbes.EnqueueBeforeAsk, ct);
        _faults.FailStepCommitOnce();

        Assert.Equal(RunOnceStatus.Retrying, await Runtime.RunOnceAsync(job, ct));
        Assert.True(_faults.StepOpenAsked.IsCompleted);
        var earlier = await JobByKeyAsync(run.Marker, ct);
        Assert.NotNull(earlier);
        Assert.Equal(0, await CountMarkersAsync(run, ct));
        Assert.Empty(await ReadStepsAsync(job.JobId, ct));

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(job, ct));
        Assert.Equal(earlier.Id, (await JobByKeyAsync(run.Marker, ct))?.Id);
        Assert.Equal(1, await CountMarkersAsync(run, ct));
        Assert.Equal(StepStatus.Succeeded, Assert.Single(await ReadStepsAsync(job.JobId, ct)).Status);
    }

    [Fact(DisplayName = "A recorded step replays its stored result without running its body")]
    public async Task Recorded_step_replays_without_running_its_body()
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(StepTransactionProbes.Replay, ct);

        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(1, await CountMarkersAsync(run, ct));

        Assert.Equal(ControlAction.Applied, (await Jobs.RaiseSignalAsync(enqueued, "proceed", JobPayload.None, ct: ct)).Action);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));

        Assert.Single(StepTransactionProbes.KeysOf(enqueued.JobId));
        Assert.Equal(1, await CountMarkersAsync(run, ct));
        Assert.Equal(run.Marker, await Jobs.GetResultAsync<string>(enqueued, ct));
    }

    [Theory(
        DisplayName = "An at-most-once step commits after a caught error and rolls back before recording a failure that escapes the body"
    )]
    [InlineData(StepTransactionProbes.EnqueueThrowOnce, false)]
    [InlineData(StepTransactionProbes.ContextCall, false)]
    [InlineData(StepTransactionProbes.ContextCallCaught, true)]
    [InlineData(StepTransactionProbes.InvalidSequence, true)]
    public async Task At_most_once_records_the_outcome_of_the_body(string then, bool caught)
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(then, ct, atMostOnce: true);

        Assert.Equal(caught ? RunOnceStatus.Succeeded : RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(caught ? StepStatus.Succeeded : StepStatus.Failed, Assert.Single(await ReadStepsAsync(enqueued.JobId, ct)).Status);
        Assert.Equal(caught ? 1 : 0, await CountMarkersAsync(run, ct));
        Assert.Null(await JobByKeyAsync(run.Marker, ct));
        Assert.Single(StepTransactionProbes.KeysOf(enqueued.JobId));
    }

    [Theory(DisplayName = "A missing commit interrupts at-most-once and allows a retry with recordStart alone")]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Missing_commit_leaves_the_start(bool atMostOnce, bool recordStart)
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync("", ct, atMostOnce, recordStart);
        _faults.FailStepCommitOnce();

        Assert.Equal(RunOnceStatus.Retrying, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(0, await CountMarkersAsync(run, ct));
        Assert.Equal(StepStatus.Pending, Assert.Single(await ReadStepsAsync(enqueued.JobId, ct)).Status);

        Assert.Equal(atMostOnce ? RunOnceStatus.Failed : RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(
            atMostOnce ? StepStatus.Interrupted : StepStatus.Succeeded,
            Assert.Single(await ReadStepsAsync(enqueued.JobId, ct)).Status
        );
        Assert.Equal(atMostOnce ? 0 : 1, await CountMarkersAsync(run, ct));
        Assert.Equal(atMostOnce ? 1 : 2, StepTransactionProbes.KeysOf(enqueued.JobId).Count);
    }

    [Theory(DisplayName = "A body that commits, rolls back or disposes the step's transaction fails the step for good")]
    [InlineData(StepTransactionProbes.Commit, 1)]
    [InlineData(StepTransactionProbes.Rollback, 0)]
    [InlineData(StepTransactionProbes.Dispose, 0)]
    public async Task Body_that_ends_the_transaction_fails_the_step_for_good(string then, long markersLeft)
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(then, ct);

        // Not retried, with an attempt left: a retry would run the same body.
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));

        var failed = await ReadLatestEventAsync(enqueued.JobId, EventCode.JobFailed, ct);
        Assert.Equal(EventReason.NonRetryableException, EventDetail(failed, "reason"));
        Assert.Contains("committed, rolled back or disposed the step's transaction", failed.EventMessage, StringComparison.Ordinal);
        Assert.Empty(await ReadStepsAsync(enqueued.JobId, ct));
        // A row the body committed itself stays, without a record: the one case the guide forbids.
        Assert.Equal(markersLeft, await CountMarkersAsync(run, ct));
    }

    [Theory(DisplayName = "After the first ask an enqueue is refused off the step's transaction, and on it for a child of the running job")]
    [InlineData(StepTransactionProbes.EnqueueApart, "goes on the step's transaction")]
    [InlineData(StepTransactionProbes.EnqueueChild, "cannot name the running job as its parent")]
    public async Task Enqueue_that_is_not_the_steps_own_is_refused(string then, string reason)
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(then, ct);

        Assert.Equal(RunOnceStatus.Retrying, await Runtime.RunOnceAsync(enqueued, ct));

        var failed = await ReadLatestEventAsync(enqueued.JobId, EventCode.JobExecutionFailed, ct);
        Assert.Contains(reason, failed.EventMessage, StringComparison.Ordinal);
        Assert.Empty(await Db.From<JobEntity>().Where(j => j.ParentJobId == enqueued.JobId).ToListAsync(ct));
        Assert.Null(await JobByKeyAsync(run.Marker, ct));
        Assert.Equal(0, await CountMarkersAsync(run, ct));
        Assert.Empty(await ReadStepsAsync(enqueued.JobId, ct));
    }

    [Fact(DisplayName = "A result that cannot be stored rolls the body's write back and fails the step for good")]
    public async Task Result_that_cannot_be_stored_rolls_back()
    {
        var ct = TestContext.Current.CancellationToken;
        var run = new StepTransactionRun(await EnsureProbeTableAsync(ct), Unique("marker"));
        var unstorable = JobPayload.Json(new StepUnstorable(run.Table, run.Marker));
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-step-transaction-unserializable", unstorable), ct);

        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));

        Assert.Equal(0, await CountMarkersAsync(run, ct));
        Assert.Empty(await ReadStepsAsync(enqueued.JobId, ct));
    }

    // A completion wakes every namespace only for a child that released its parent, so here the wake is the step's.
    [Fact(DisplayName = "A job enqueued on the step's transaction wakes a worker once the step has committed, and not before")]
    public async Task Enqueue_inside_wakes_a_worker_after_the_commit()
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, _) = await EnqueueAsync(StepTransactionProbes.EnqueueThrowOnce, ct);
        int Woken() => _wakeups.Published.Count(c => c.Kind == WorkerWakeupChannelKind.AllWorkerNamespaces);
        var before = Woken();

        Assert.Equal(RunOnceStatus.Retrying, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(before, Woken());

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(before + 1, Woken());
    }

    [Theory(DisplayName = "A commit whose answer is lost ends the attempt, and the next attempt replays the step the commit stored")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Lost_commit_answer_ends_the_attempt_and_the_step_replays(bool atMostOnce, bool recordStart)
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync("", ct, atMostOnce, recordStart);
        _faults.LoseStepCommitAnswerOnce();

        Assert.Equal(RunOnceStatus.Retrying, await Runtime.RunOnceAsync(enqueued, ct));
        var failed = await ReadLatestEventAsync(enqueued.JobId, EventCode.JobExecutionFailed, ct);
        Assert.Equal(StepTransactionProbes.Step, EventDetail(failed, "step"));
        Assert.Contains("after the step's commit", failed.EventMessage, StringComparison.Ordinal);
        Assert.Contains("cannot tell whether the step was stored", failed.EventMessage, StringComparison.Ordinal);
        Assert.Equal(StepStatus.Succeeded, Assert.Single(await ReadStepsAsync(enqueued.JobId, ct)).Status);
        Assert.Equal(1, await CountMarkersAsync(run, ct));

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(1, await CountMarkersAsync(run, ct));
        Assert.Single(StepTransactionProbes.KeysOf(enqueued.JobId));
        Assert.Equal(run.Marker, await Jobs.GetResultAsync<string>(enqueued, ct));
    }

    [Theory(
        DisplayName = "A commit that fails before it lands stores nothing, and the retry runs the body again, also inside a step that caught the failure"
    )]
    [InlineData("")]
    [InlineData(StepTransactionProbes.InsideCaught)]
    public async Task Failed_commit_stores_nothing_and_the_retry_runs_the_body(string then)
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(then, ct);
        _faults.FailStepCommitOnce();

        Assert.Equal(RunOnceStatus.Retrying, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(0, await CountMarkersAsync(run, ct));
        Assert.Empty(await ReadStepsAsync(enqueued.JobId, ct));

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(1, await CountMarkersAsync(run, ct));
        Assert.Equal(2, StepTransactionProbes.KeysOf(enqueued.JobId).Count);
    }

    [Fact(DisplayName = "A handler that catches the lost answer cannot go on: its context refuses, and the attempt still ends")]
    public async Task Handler_that_catches_the_lost_answer_cannot_go_on()
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(StepTransactionProbes.CatchUnknown, ct);
        _faults.LoseStepCommitAnswerOnce();

        Assert.Equal(RunOnceStatus.Retrying, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(0, await CountVariableAsync(enqueued.JobId, StepTransactionProbes.AfterUnknownVariable, ct));

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(run.Marker, await Jobs.GetResultAsync<string>(enqueued, ct));
        Assert.Equal(1, await CountMarkersAsync(run, ct));
    }

    [Fact(DisplayName = "On the last allowed attempt a lost answer fails the job, and what the commit stored stays with its record")]
    public async Task Lost_answer_on_the_last_attempt_fails_the_job_and_keeps_what_was_stored()
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(StepTransactionProbes.EnqueueThrowOnce, ct);
        Assert.Equal(RunOnceStatus.Retrying, await Runtime.RunOnceAsync(enqueued, ct));
        _faults.LoseStepCommitAnswerOnce();

        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));

        var failed = await ReadLatestEventAsync(enqueued.JobId, EventCode.JobFailed, ct);
        Assert.Equal(StepTransactionProbes.Step, EventDetail(failed, "step"));
        Assert.Contains("after the step's commit", failed.EventMessage, StringComparison.Ordinal);
        Assert.Contains("would check", failed.EventMessage, StringComparison.Ordinal);
        Assert.Equal(1, await CountMarkersAsync(run, ct));
        Assert.NotNull(await JobByKeyAsync(run.Marker, ct));
        Assert.Equal(StepStatus.Succeeded, Assert.Single(await ReadStepsAsync(enqueued.JobId, ct)).Status);
    }

    [Fact(DisplayName = "Two attempts inside one step store it once: the attempt that lost its job stores nothing")]
    public async Task Attempt_that_lost_its_job_stores_nothing()
    {
        Assert.SkipWhen(
            Db.Provider == DbProvider.Sqlite,
            "SQLite runs one writer at a time, so nothing takes the job while the body holds the write lock."
        );
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var (enqueued, run) = await EnqueueAsync(StepTransactionProbes.HoldOnce, ct);
        var lost = Runtime.RunOnceAsync(enqueued, ct);
        await StepTransactionProbes.Holding(enqueued.JobId).WaitAsync(SpecWaits.Gate, ct);

        // The job goes to a second attempt, which stores the step while the first still holds its transaction open.
        await ChaosSpecHelpers.ExpireLeaseAsync(Db, enqueued.JobId, ct);
        Assert.Equal(1, await ChaosSpecHelpers.ReclaimAsync(Services, ns, ct));
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));

        StepTransactionProbes.Release(enqueued.JobId);
        await Record.ExceptionAsync(() => lost.WaitAsync(SpecWaits.Gate, ct));

        Assert.True(lost.IsCompleted);
        Assert.Equal(1, await CountMarkersAsync(run, ct));
        Assert.Equal(StepStatus.Succeeded, Assert.Single(await ReadStepsAsync(enqueued.JobId, ct)).Status);
    }

    [Fact(DisplayName = "A lease that lapsed while the body held the transaction loses nothing while the attempt still holds its job")]
    public async Task Lapsed_lease_alone_loses_nothing()
    {
        Assert.SkipWhen(
            Db.Provider == DbProvider.Sqlite,
            "SQLite runs one writer at a time, so nothing writes the lease while the body holds the write lock."
        );
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(StepTransactionProbes.HoldOnce, ct);
        var attempt = Runtime.RunOnceAsync(enqueued, ct);
        await StepTransactionProbes.Holding(enqueued.JobId).WaitAsync(SpecWaits.Gate, ct);

        await ChaosSpecHelpers.ExpireLeaseAsync(Db, enqueued.JobId, ct);
        StepTransactionProbes.Release(enqueued.JobId);

        Assert.Equal(RunOnceStatus.Succeeded, await attempt.WaitAsync(SpecWaits.Gate, ct));
        Assert.Equal(1, await CountMarkersAsync(run, ct));
    }

    private async Task<(EnqueueJobResponse Enqueued, StepTransactionRun Run)> EnqueueAsync(
        string then,
        CancellationToken ct,
        bool atMostOnce = false,
        bool recordStart = false
    )
    {
        var run = new StepTransactionRun(await EnsureProbeTableAsync(ct), Unique("marker"), then, atMostOnce, recordStart);
        return (await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-step-transaction", JobPayload.Json(run)), ct), run);
    }

    private async Task<string> EnsureProbeTableAsync(CancellationToken ct)
    {
        await using var connection = await Db.OpenConnectionAsync(ct);
        return await Fixture.EnsureBusinessProbeTableAsync(connection, Schema.SchemaName, ProbeTable);
    }

    private async Task<long> CountMarkersAsync(StepTransactionRun run, CancellationToken ct)
    {
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var count = connection.CreateCommand();
        count.CommandText = $"SELECT COUNT(*) FROM {run.Table} WHERE marker = @marker";
        var marker = count.CreateParameter();
        marker.ParameterName = "@marker";
        marker.Value = run.Marker;
        count.Parameters.Add(marker);
        return Convert.ToInt64(await count.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private async Task<JobEntity?> JobByKeyAsync(string idempotencyKey, CancellationToken ct) =>
        await Db.From<JobEntity>().Where(j => j.IdempotencyKey == idempotencyKey).SingleOrDefaultAsync(ct);

    private async Task<IReadOnlyList<StepEntity>> ReadStepsAsync(long jobId, CancellationToken ct) =>
        await Db.From<StepEntity>().Where(s => s.JobId == jobId).ToListAsync(ct);
}
