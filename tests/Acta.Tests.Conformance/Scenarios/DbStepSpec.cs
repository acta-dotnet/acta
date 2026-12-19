using System.Globalization;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// Conformance for database steps: <c>ctx.RunDbStepAsync</c> commits what its body writes on the step's transaction
/// together with the step's record. Each fact runs the probe body against a business table of the suite's own and reads
/// which of the business row, the step's record and a job enqueued inside were stored.
/// </summary>
[ConformanceSpec(
    "steps.database-step",
    "RunDbStepAsync commits the body's writes with the step's record",
    Area = "Steps",
    Contract = "A database step's writes on its transaction are stored with its record or not at all, and a context call in its body is refused."
)]
[Deploys("add-numbers", "job-db-step", "job-db-step-unserializable")]
public sealed class DbStepSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<DbStepSpec>>
{
    private const string ProbeTable = "acta_txn_dbstep";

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
        Assert.Equal((DbStepProbes.Step, StepStatus.Succeeded), (step.StepName, step.Status));
        Assert.NotNull(step.Result);
        Assert.Equal(run.Marker, await Jobs.GetResultAsync<string>(enqueued, ct));
    }

    [Fact(
        DisplayName = "A body that throws leaves no row, no enqueued job and no record, and the retry stores all three under the same key"
    )]
    public async Task Throwing_body_leaves_nothing_and_the_retry_stores_all()
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(DbStepProbes.EnqueueThrowOnce, ct);

        Assert.Equal(RunOnceStatus.Retrying, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(0, await CountMarkersAsync(run, ct));
        Assert.Null(await JobByKeyAsync(run.Marker, ct));
        Assert.Empty(await ReadStepsAsync(enqueued.JobId, ct));

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(1, await CountMarkersAsync(run, ct));
        Assert.NotNull(await JobByKeyAsync(run.Marker, ct));
        Assert.Equal(StepStatus.Succeeded, Assert.Single(await ReadStepsAsync(enqueued.JobId, ct)).Status);

        // An effect outside the transaction carries this key, so both runs of the body must read one value.
        var keys = DbStepProbes.KeysOf(enqueued.JobId);
        Assert.Equal(2, keys.Count);
        Assert.Single(keys.Distinct(StringComparer.Ordinal));
    }

    [Fact(DisplayName = "A recorded database step replays its stored result without running its body")]
    public async Task Recorded_step_replays_without_running_its_body()
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(DbStepProbes.Replay, ct);

        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(1, await CountMarkersAsync(run, ct));

        Assert.Equal(ControlAction.Applied, (await Jobs.RaiseSignalAsync(enqueued, "proceed", JobPayload.None, ct: ct)).Action);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));

        Assert.Single(DbStepProbes.KeysOf(enqueued.JobId));
        Assert.Equal(1, await CountMarkersAsync(run, ct));
        Assert.Equal(run.Marker, await Jobs.GetResultAsync<string>(enqueued, ct));
    }

    [Fact(DisplayName = "A body that never reads the step's transaction records as an ordinary step")]
    public async Task Body_that_never_asks_records_as_an_ordinary_step()
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(DbStepProbes.NoAsk, ct);

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));

        Assert.Equal(0, await CountMarkersAsync(run, ct));
        Assert.Equal(StepStatus.Succeeded, Assert.Single(await ReadStepsAsync(enqueued.JobId, ct)).Status);
        Assert.Equal(run.Marker, await Jobs.GetResultAsync<string>(enqueued, ct));
    }

    [Fact(DisplayName = "A call on the job's context inside the body is refused before it writes, and the body's write rolls back")]
    public async Task Context_call_inside_the_body_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(DbStepProbes.ContextCall, ct);

        Assert.Equal(RunOnceStatus.Retrying, await Runtime.RunOnceAsync(enqueued, ct));

        var failed = await ReadLatestEventAsync(enqueued.JobId, EventCode.JobExecutionFailed, ct);
        Assert.Contains("SetVariableAsync inside the database step 'save' is refused", failed.EventMessage, StringComparison.Ordinal);
        Assert.Equal(0, await CountVariableAsync(enqueued.JobId, DbStepProbes.InsideVariable, ct));
        Assert.Equal(0, await CountMarkersAsync(run, ct));
        Assert.Empty(await ReadStepsAsync(enqueued.JobId, ct));
    }

    [Theory(DisplayName = "A body that commits, rolls back or disposes the step's transaction fails the step for good")]
    [InlineData(DbStepProbes.Commit, 1)]
    [InlineData(DbStepProbes.Rollback, 0)]
    [InlineData(DbStepProbes.Dispose, 0)]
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

    [Fact(DisplayName = "An enqueue on the step's transaction that names the running job as its parent is refused")]
    public async Task Child_of_the_running_job_on_the_transaction_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(DbStepProbes.EnqueueChild, ct);

        Assert.Equal(RunOnceStatus.Retrying, await Runtime.RunOnceAsync(enqueued, ct));

        var failed = await ReadLatestEventAsync(enqueued.JobId, EventCode.JobExecutionFailed, ct);
        Assert.Contains("cannot name the running job as its parent", failed.EventMessage, StringComparison.Ordinal);
        Assert.Empty(await Db.From<JobEntity>().Where(j => j.ParentJobId == enqueued.JobId).ToListAsync(ct));
        Assert.Equal(0, await CountMarkersAsync(run, ct));
        Assert.Empty(await ReadStepsAsync(enqueued.JobId, ct));
    }

    [Fact(DisplayName = "A stop that cancels the body before the commit rolls its write back")]
    public async Task Stop_while_the_body_runs_rolls_back()
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(DbStepProbes.Hold, ct);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var attempt = Runtime.RunOnceAsync(enqueued, stop.Token);
        await DbStepProbes.Holding(enqueued.JobId).WaitAsync(SpecWaits.Gate, ct);
        await stop.CancelAsync();
        await Record.ExceptionAsync(() => attempt.WaitAsync(SpecWaits.Gate, ct));

        Assert.True(attempt.IsCompleted);
        Assert.Equal(0, await CountMarkersAsync(run, ct));
        Assert.Empty(await ReadStepsAsync(enqueued.JobId, ct));
    }

    [Fact(DisplayName = "A result that cannot be stored rolls the body's write back and fails the step for good")]
    public async Task Result_that_cannot_be_stored_rolls_back()
    {
        var ct = TestContext.Current.CancellationToken;
        var run = new DbStepRun(await EnsureProbeTableAsync(ct), Unique("marker"));
        var unstorable = JobPayload.Json(new DbStepUnstorable(run.Table, run.Marker));
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-db-step-unserializable", unstorable), ct);

        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));

        Assert.Equal(0, await CountMarkersAsync(run, ct));
        Assert.Empty(await ReadStepsAsync(enqueued.JobId, ct));
    }

    // A completion wakes every namespace only for a child that released its parent, so here the wake is the step's.
    [Fact(DisplayName = "A job enqueued on the step's transaction wakes a worker once the step has committed, and not before")]
    public async Task Enqueue_inside_wakes_a_worker_after_the_commit()
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, _) = await EnqueueAsync(DbStepProbes.EnqueueThrowOnce, ct);
        int Woken() => _wakeups.Published.Count(c => c.Kind == WorkerWakeupChannelKind.AllWorkerNamespaces);
        var before = Woken();

        Assert.Equal(RunOnceStatus.Retrying, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(before, Woken());

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(before + 1, Woken());
    }

    [Fact(DisplayName = "A commit whose answer is lost ends the attempt, and the next attempt replays the step the commit stored")]
    public async Task Lost_commit_answer_ends_the_attempt_and_the_step_replays()
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(then: "", ct);
        _faults.LoseStepCommitAnswerOnce();

        Assert.Equal(RunOnceStatus.Retrying, await Runtime.RunOnceAsync(enqueued, ct));
        var failed = await ReadLatestEventAsync(enqueued.JobId, EventCode.JobExecutionFailed, ct);
        Assert.Contains("cannot tell whether the step was stored", failed.EventMessage, StringComparison.Ordinal);
        Assert.Equal(1, await CountMarkersAsync(run, ct));

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(1, await CountMarkersAsync(run, ct));
        Assert.Single(DbStepProbes.KeysOf(enqueued.JobId));
        Assert.Equal(run.Marker, await Jobs.GetResultAsync<string>(enqueued, ct));
    }

    [Fact(DisplayName = "A commit that fails before it lands stores nothing, and the retry runs the body again")]
    public async Task Failed_commit_stores_nothing_and_the_retry_runs_the_body()
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(then: "", ct);
        _faults.FailStepCommitOnce();

        Assert.Equal(RunOnceStatus.Retrying, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(0, await CountMarkersAsync(run, ct));
        Assert.Empty(await ReadStepsAsync(enqueued.JobId, ct));

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(1, await CountMarkersAsync(run, ct));
        Assert.Equal(2, DbStepProbes.KeysOf(enqueued.JobId).Count);
    }

    [Fact(DisplayName = "A handler that catches the lost answer cannot go on: its context refuses, and the attempt still ends")]
    public async Task Handler_that_catches_the_lost_answer_cannot_go_on()
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(DbStepProbes.CatchUnknown, ct);
        _faults.LoseStepCommitAnswerOnce();

        Assert.Equal(RunOnceStatus.Retrying, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(0, await CountVariableAsync(enqueued.JobId, DbStepProbes.AfterUnknownVariable, ct));

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(run.Marker, await Jobs.GetResultAsync<string>(enqueued, ct));
        Assert.Equal(1, await CountMarkersAsync(run, ct));
    }

    [Fact(DisplayName = "On the last allowed attempt a lost answer fails the job, and what the commit stored stays with its record")]
    public async Task Lost_answer_on_the_last_attempt_fails_the_job_and_keeps_what_was_stored()
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(DbStepProbes.EnqueueThrowOnce, ct);
        Assert.Equal(RunOnceStatus.Retrying, await Runtime.RunOnceAsync(enqueued, ct));
        _faults.LoseStepCommitAnswerOnce();

        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));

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
        var (enqueued, run) = await EnqueueAsync(DbStepProbes.HoldOnce, ct);
        var lost = Runtime.RunOnceAsync(enqueued, ct);
        await DbStepProbes.Holding(enqueued.JobId).WaitAsync(SpecWaits.Gate, ct);

        // The job goes to a second attempt, which stores the step while the first still holds its transaction open.
        await ChaosSpecHelpers.ExpireLeaseAsync(Db, enqueued.JobId, ct);
        Assert.Equal(1, await ChaosSpecHelpers.ReclaimAsync(Services, ns, ct));
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));

        DbStepProbes.Release(enqueued.JobId);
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
        var (enqueued, run) = await EnqueueAsync(DbStepProbes.HoldOnce, ct);
        var attempt = Runtime.RunOnceAsync(enqueued, ct);
        await DbStepProbes.Holding(enqueued.JobId).WaitAsync(SpecWaits.Gate, ct);

        await ChaosSpecHelpers.ExpireLeaseAsync(Db, enqueued.JobId, ct);
        DbStepProbes.Release(enqueued.JobId);

        Assert.Equal(RunOnceStatus.Succeeded, await attempt.WaitAsync(SpecWaits.Gate, ct));
        Assert.Equal(1, await CountMarkersAsync(run, ct));
    }

    private async Task<(EnqueueJobResponse Enqueued, DbStepRun Run)> EnqueueAsync(string then, CancellationToken ct)
    {
        var run = new DbStepRun(await EnsureProbeTableAsync(ct), Unique("marker"), then);
        return (await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-db-step", JobPayload.Json(run)), ct), run);
    }

    private async Task<string> EnsureProbeTableAsync(CancellationToken ct)
    {
        await using var connection = await Db.OpenConnectionAsync(ct);
        return await Fixture.EnsureBusinessProbeTableAsync(connection, Schema.SchemaName, ProbeTable);
    }

    private async Task<long> CountMarkersAsync(DbStepRun run, CancellationToken ct)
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
