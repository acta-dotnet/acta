using System.Globalization;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// Conformance for the connection of a step: the step takes one where its body asks for the transaction, not
/// before. From that ask the step refuses operations on the job's context.
/// </summary>
[ConformanceSpec(
    "steps.connection",
    "A step takes its connection where its body asks",
    Area = "Steps",
    Contract = "The first ask closes the job context and waits for a connection. A stop while opening or while the body holds the connection leaves no write."
)]
[Deploys("job-step-transaction", "add-numbers")]
public sealed class StepConnectionSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<StepConnectionSpec>>
{
    private const string ProbeTable = "acta_txn_step";

    private StoreFaultPlan _faults = null!;

    protected override void ConfigureServices(IServiceCollection services, string testNamespace)
    {
        base.ConfigureServices(services, testNamespace);
        _faults = services.AddStoreFaultInjection();
    }

    [Fact(DisplayName = "A body that makes no database ask records its result without opening a step transaction")]
    public async Task Body_that_never_asks_records_without_opening_a_transaction()
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(StepTransactionProbes.NoAsk, ct);

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(enqueued, ct));

        Assert.False(_faults.StepOpenAsked.IsCompleted);
        Assert.Equal(0, await CountMarkersAsync(run, ct));
        Assert.Equal(StepStatus.Succeeded, Assert.Single(await ReadStepsAsync(enqueued.JobId, ct)).Status);
        Assert.Equal(run.Marker, await Jobs.GetResultAsync<string>(enqueued, ct));
    }

    [Fact(DisplayName = "A wait before the first ask suspends the job and the resumed body writes once")]
    public async Task Wait_before_the_ask_suspends_and_the_resumed_body_writes_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var (job, run) = await EnqueueAsync(StepTransactionProbes.WaitBeforeAsk, ct);

        Assert.Equal(RunOnceStatus.Suspended, await Runtime.RunOnceAsync(job, ct));
        Assert.False(_faults.StepOpenAsked.IsCompleted);
        Assert.Empty(await ReadStepsAsync(job.JobId, ct));
        Assert.Equal(0, await CountMarkersAsync(run, ct));

        Assert.Equal(ControlAction.Applied, (await Jobs.RaiseSignalAsync(job, "proceed", JobPayload.None, ct: ct)).Action);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(job, ct));
        Assert.Equal(2, StepTransactionProbes.KeysOf(job.JobId).Count);
        Assert.Equal(1, await CountMarkersAsync(run, ct));
        Assert.Equal(StepStatus.Succeeded, Assert.Single(await ReadStepsAsync(job.JobId, ct)).Status);
    }

    [Fact(
        DisplayName = "Every job operation after the first ask is refused before argument checks, even when the body catches the refusal"
    )]
    public async Task Every_job_operation_is_refused_before_anything_else_after_the_ask()
    {
        var ct = TestContext.Current.CancellationToken;
        var (job, run) = await EnqueueAsync(StepTransactionProbes.CheckContext, ct);

        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(job, ct));
        Assert.NotEmpty(StepTransactionProbes.JobOperations);
        Assert.Empty(StepTransactionProbes.OpenCallsOf(job.JobId));
        Assert.Equal(1, await CountMarkersAsync(run, ct));
        Assert.Equal(StepStatus.Succeeded, Assert.Single(await ReadStepsAsync(job.JobId, ct)).Status);
    }

    [Theory(
        DisplayName = "A write before the first ask stands. A later refusal lets the step commit if caught and the job retry otherwise."
    )]
    [InlineData(StepTransactionProbes.ContextCall)]
    [InlineData(StepTransactionProbes.ContextCallCaught)]
    public async Task Context_call_before_the_ask_stands_and_one_after_it_is_refused(string then)
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(then, ct);

        var expected = then == StepTransactionProbes.ContextCallCaught ? RunOnceStatus.Succeeded : RunOnceStatus.Retrying;
        Assert.Equal(expected, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(1, await CountVariableAsync(enqueued.JobId, StepTransactionProbes.BeforeVariable, ct));
        Assert.Equal(0, await CountVariableAsync(enqueued.JobId, StepTransactionProbes.InsideVariable, ct));
        if (expected == RunOnceStatus.Succeeded)
        {
            Assert.Equal(1, await CountMarkersAsync(run, ct));
            Assert.Equal(StepStatus.Succeeded, Assert.Single(await ReadStepsAsync(enqueued.JobId, ct)).Status);
        }
        else
        {
            var failed = await ReadLatestEventAsync(enqueued.JobId, EventCode.JobExecutionFailed, ct);
            Assert.Contains("SetVariableAsync inside step 'save' is refused", failed.EventMessage, StringComparison.Ordinal);
            Assert.Equal(0, await CountMarkersAsync(run, ct));
            Assert.Empty(await ReadStepsAsync(enqueued.JobId, ct));
        }
    }

    // A step is stored under its job and its name alone, so one inside another step starts and is interrupted as one
    // that runs by itself is.
    [Theory(
        DisplayName = "A loss inside an at-most-once step interrupts it without repeating its body, alone or inside another step, before or after its first database ask"
    )]
    [InlineData(null, StepTransactionProbes.HoldBeforeAsk)]
    [InlineData(false, StepTransactionProbes.HoldBeforeAsk)]
    [InlineData(true, StepTransactionProbes.HoldBeforeAsk)]
    [InlineData(null, StepTransactionProbes.HoldOnce)]
    [InlineData(false, StepTransactionProbes.HoldOnce)]
    [InlineData(true, StepTransactionProbes.HoldOnce)]
    public async Task Loss_inside_an_at_most_once_step_interrupts_it(bool? outer, string then)
    {
        Assert.SkipWhen(
            then == StepTransactionProbes.HoldOnce && Db.Provider == DbProvider.Sqlite,
            "SQLite runs one writer at a time, so nothing takes the job while the body holds the write lock."
        );
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(then, ct, atMostOnce: true, outer: outer);
        // A claim by id is one tick, and a row that a neighbour holds for a moment answers NothingClaimed before the body
        // ran: tick again then. Once the body holds there is no retry: the test runner's retry on a fenced attempt would
        // itself claim the replay.
        var holding = StepTransactionProbes.Holding(enqueued.JobId).WaitAsync(SpecWaits.Gate, ct);
        var lost = Runtime.RunOnceAsync(TestNamespace, enqueued.JobId, ct);
        while (await Task.WhenAny(lost, holding) == lost)
        {
            Assert.Equal(RunOnceStatus.NothingClaimed, await lost);
            await Task.Delay(25, ct);
            lost = Runtime.RunOnceAsync(TestNamespace, enqueued.JobId, ct);
        }
        try
        {
            await holding;
            Assert.Equal(then == StepTransactionProbes.HoldOnce, _faults.StepOpenAsked.IsCompleted);
            var started = await ReadStepsAsync(enqueued.JobId, ct);
            Assert.Equal(outer == true ? 2 : 1, started.Count);
            Assert.All(started, s => Assert.Equal(StepStatus.Pending, s.Status));
            await ChaosSpecHelpers.ExpireLeaseAsync(Db, enqueued.JobId, ct);
            Assert.Equal(1, await ChaosSpecHelpers.ReclaimAsync(Services, Runtime.RegisteredNamespaceIds[TestNamespace], ct));
        }
        finally
        {
            StepTransactionProbes.Release(enqueued.JobId);
        }

        Assert.Equal(RunOnceStatus.NothingClaimed, await lost.WaitAsync(SpecWaits.Gate, ct));
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));
        var steps = (await ReadStepsAsync(enqueued.JobId, ct)).ToDictionary(s => s.StepName, s => s.Status);
        if (outer == true)
        {
            // The step around it is interrupted first, so its body never reaches the inner step, which stays started.
            Assert.Equal(StepStatus.Interrupted, steps[StepTransactionProbes.OuterStep]);
            Assert.Equal(StepStatus.Pending, steps[StepTransactionProbes.Step]);
        }
        else
        {
            Assert.Equal(StepStatus.Interrupted, steps[StepTransactionProbes.Step]);
            Assert.Single(steps);
        }

        // An ordinary step around it runs its body again, and that body finds the inner step interrupted.
        Assert.Equal(
            outer switch
            {
                null => 0,
                false => 2,
                true => 1,
            },
            StepTransactionProbes.OuterRunsOf(enqueued.JobId)
        );
        Assert.Single(StepTransactionProbes.KeysOf(enqueued.JobId));
        Assert.Equal(0, await CountMarkersAsync(run, ct));
    }

    // A call to another system that held a pooled connection for its whole length would let a worker run only as many
    // such steps as the pool has connections.
    [Theory(DisplayName = "Before the first ask the step holds no connection and any requested start is already stored")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Only_the_start_is_visible_before_the_ask_then_the_write_commits_with_success(bool atMostOnce, bool recordStart)
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(StepTransactionProbes.HoldBeforeAsk, ct, atMostOnce, recordStart);

        var attempt = Runtime.RunOnceAsync(enqueued, ct);
        try
        {
            await StepTransactionProbes.Holding(enqueued.JobId).WaitAsync(SpecWaits.Gate, ct);
            Assert.False(_faults.StepOpenAsked.IsCompleted);
            Assert.Equal(0, await CountMarkersAsync(run, ct));
            var steps = await ReadStepsAsync(enqueued.JobId, ct);
            if (atMostOnce || recordStart)
            {
                Assert.Equal(StepStatus.Pending, Assert.Single(steps).Status);
            }
            else
            {
                Assert.Empty(steps);
            }
        }
        finally
        {
            StepTransactionProbes.Release(enqueued.JobId);
        }

        Assert.Equal(RunOnceStatus.Succeeded, await attempt.WaitAsync(SpecWaits.Gate, ct));
        Assert.True(_faults.StepOpenAsked.IsCompleted);
        Assert.Equal(StepStatus.Succeeded, Assert.Single(await ReadStepsAsync(enqueued.JobId, ct)).Status);
        Assert.Equal(1, await CountMarkersAsync(run, ct));
    }

    // A step that waited in a read of its transaction, which cannot await, held a thread for as long as the pool had no
    // connection to give.
    [Fact(
        DisplayName = "A step whose body asks for its transaction waits for a connection there, and its attempt goes on once one is given"
    )]
    public async Task Step_waits_for_its_connection_where_its_body_asks()
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(then: "", ct);
        _faults.HoldStepOpens();

        var attempt = Runtime.RunOnceAsync(enqueued, ct);
        await _faults.StepOpenAsked.WaitAsync(SpecWaits.Gate, ct);

        Assert.False(attempt.IsCompleted);
        Assert.Single(StepTransactionProbes.KeysOf(enqueued.JobId));
        Assert.Equal(0, await CountMarkersAsync(run, ct));

        _faults.ReleaseStepOpens();
        Assert.Equal(RunOnceStatus.Succeeded, await attempt.WaitAsync(SpecWaits.Gate, ct));
        Assert.Equal(1, await CountMarkersAsync(run, ct));
    }

    [Fact(DisplayName = "A discarded helper that starts an enqueue before returning still writes on the transaction that records the step")]
    public async Task An_enqueue_left_opening_commits_with_the_record()
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(StepTransactionProbes.DiscardHelper, ct);
        _faults.HoldStepOpens();

        var attempt = Runtime.RunOnceAsync(enqueued, ct);
        try
        {
            await StepTransactionProbes.Holding(enqueued.JobId).WaitAsync(SpecWaits.Gate, ct);
            await _faults.StepOpenAsked.WaitAsync(SpecWaits.Gate, ct);
            Assert.Empty(await ReadStepsAsync(enqueued.JobId, ct));
        }
        finally
        {
            _faults.ReleaseStepOpens();
        }

        Assert.Equal(RunOnceStatus.Succeeded, await attempt.WaitAsync(SpecWaits.Gate, ct));
        Assert.Single(await Db.From<JobEntity>().Where(j => j.IdempotencyKey == run.Marker).ToListAsync(ct));
        Assert.Equal(StepStatus.Succeeded, Assert.Single(await ReadStepsAsync(enqueued.JobId, ct)).Status);
    }

    [Fact(DisplayName = "A stop while a step waits for its connection ends the attempt with nothing stored")]
    public async Task Stop_while_the_step_waits_for_its_connection_stores_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(then: "", ct);
        _faults.HoldStepOpens();

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var attempt = Runtime.RunOnceAsync(enqueued, stop.Token);
        await _faults.StepOpenAsked.WaitAsync(SpecWaits.Gate, ct);
        await stop.CancelAsync();
        await Record.ExceptionAsync(() => attempt.WaitAsync(SpecWaits.Gate, ct));

        Assert.True(attempt.IsCompleted);
        Assert.Equal(0, await CountMarkersAsync(run, ct));
        Assert.Empty(await ReadStepsAsync(enqueued.JobId, ct));
    }

    [Fact(DisplayName = "A stop that cancels the body before the commit rolls its write back")]
    public async Task Stop_while_the_body_runs_rolls_back()
    {
        var ct = TestContext.Current.CancellationToken;
        var (enqueued, run) = await EnqueueAsync(StepTransactionProbes.Hold, ct);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var attempt = Runtime.RunOnceAsync(enqueued, stop.Token);
        await StepTransactionProbes.Holding(enqueued.JobId).WaitAsync(SpecWaits.Gate, ct);
        await stop.CancelAsync();
        await Record.ExceptionAsync(() => attempt.WaitAsync(SpecWaits.Gate, ct));

        Assert.True(attempt.IsCompleted);
        Assert.Equal(0, await CountMarkersAsync(run, ct));
        Assert.Empty(await ReadStepsAsync(enqueued.JobId, ct));
    }

    private async Task<(EnqueueJobResponse Enqueued, StepTransactionRun Run)> EnqueueAsync(
        string then,
        CancellationToken ct,
        bool atMostOnce = false,
        bool recordStart = false,
        bool? outer = null
    )
    {
        await using var connection = await Db.OpenConnectionAsync(ct);
        var table = await Fixture.EnsureBusinessProbeTableAsync(connection, Schema.SchemaName, ProbeTable);
        var run = new StepTransactionRun(table, Unique("marker"), then, atMostOnce, recordStart, outer);
        return (await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-step-transaction", JobPayload.Json(run)), ct), run);
    }

    private async Task<IReadOnlyList<StepEntity>> ReadStepsAsync(long jobId, CancellationToken ct) =>
        await Db.From<StepEntity>().Where(s => s.JobId == jobId).ToListAsync(ct);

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
}
