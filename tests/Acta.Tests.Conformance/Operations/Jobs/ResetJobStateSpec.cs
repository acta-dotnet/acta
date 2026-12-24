using System.Globalization;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Jobs;

/// <summary>
/// Conformance for <c>ResetJobState</c> (<c>ctx.ResetStateAsync</c>): clears a Job's checkpoints /
/// steps rows so the next execution starts as new,
/// leaving the job row, the scheduler's firing envelope, and sibling jobs untouched, and emits one audit-filtered
/// <c>job.state-reset</c> substrate event (no status transition).
/// </summary>
[ConformanceSpec(
    "reset-job-state.clears-substrate",
    "Reset clears one job's substrate and emits an audit-gated state-reset event",
    Area = "Execution",
    Contract = "Reset clears a job's substrate rows, leaves siblings and the scheduler's firing envelope intact, and emits one audit-gated state-reset event."
)]
[Deploys("add-numbers")]
public sealed class ResetJobStateSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<ResetJobStateSpec>>
{
    // Two facts hold a row open, a checkpoint's while a reset passes it and a job's until a completion waits on it,
    // which would stall any spec that scans those tables.
    protected override bool OwnSchema => true;

    [Fact(DisplayName = "Target job substrate is cleared while sibling jobs are left untouched")]
    public async Task Reset_clears_all_substrate_for_the_job_and_leaves_siblings_intact()
    {
        var ct = TestContext.Current.CancellationToken;

        var target = await EnqueueAsync(ct);
        var sibling = await EnqueueAsync(ct);
        await SeedSubstrateAsync(Db, target, ct);
        await SeedSubstrateAsync(Db, sibling, ct);

        await Services.GetRequiredService<ResetJobStateHandler>().HandleAsync(new ResetJobStateCommand(target), ct);

        await AssertSubstrateCountsAsync(Db, target.JobId, 0, ct);
        await AssertSubstrateCountsAsync(Db, sibling.JobId, 1, ct);
    }

    [Fact(DisplayName = "The scheduler's firing envelope survives a reset while every handler slot is cleared")]
    public async Task Reset_keeps_the_firing_envelope()
    {
        var ct = TestContext.Current.CancellationToken;

        var job = await EnqueueAsync(ct);
        await SeedSubstrateAsync(Db, job, ct);

        await Services.GetRequiredService<ResetJobStateHandler>().HandleAsync(new ResetJobStateCommand(job), ct);

        await AssertSubstrateCountsAsync(Db, job.JobId, 0, ct);
        var firing = Assert.Single(
            await Db.From<CheckpointEntity>().Where(c => c.JobId == job.JobId && c.Kind == CheckpointKind.Firing).ToListAsync(ct)
        );
        Assert.Equal("sys.firing", firing.CheckpointName);
        Assert.Equal(CheckpointStatus.Pending, firing.Status);
        // The handler-state read never lists it either: the envelope is the scheduler's, shown by the firing view.
        var slots = await Jobs.ListCheckpointsAsync(new ListJobCheckpointsQuery(JobLookup.ById(job.JobId)), ct);
        Assert.DoesNotContain(slots.Items, s => s.Kind == CheckpointKind.Firing);
    }

    [Fact(DisplayName = "Each reset answers the job's reset count, one more than the last, and keeps its record")]
    public async Task Reset_counts_the_job_resets_in_a_record_that_survives()
    {
        var ct = TestContext.Current.CancellationToken;
        var job = await EnqueueAsync(ct);
        await SeedSubstrateAsync(Db, job, ct);
        var reset = Services.GetRequiredService<ResetJobStateHandler>();

        var first = await reset.HandleAsync(new ResetJobStateCommand(job), ct);
        var second = await reset.HandleAsync(new ResetJobStateCommand(job), ct);

        Assert.Equal(1, first.ResetCount);
        Assert.Equal(2, second.ResetCount);
        var record = Assert.Single(
            await Db.From<CheckpointEntity>().Where(c => c.JobId == job.JobId && c.Kind == CheckpointKind.Reset).ToListAsync(ct)
        );
        Assert.Equal("sys.reset", record.CheckpointName);
        Assert.Equal(2, record.Version);
        Assert.Null(record.Status);
        Assert.Null(record.Value);
        Assert.Equal(job.ExecutionNumber, record.ExecutionNumber);
        // The handler-state read never lists it: the record is the engine's.
        var slots = await Jobs.ListCheckpointsAsync(new ListJobCheckpointsQuery(JobLookup.ById(job.JobId)), ct);
        Assert.DoesNotContain(slots.Items, s => s.Kind == CheckpointKind.Reset);
    }

    [Fact(DisplayName = "One JobStateReset event is emitted with the job's ref as its actor and no reason")]
    public async Task Reset_emits_one_state_reset_event_with_job_actor()
    {
        var ct = TestContext.Current.CancellationToken;

        var job = await EnqueueAsync(ct);
        await SeedSubstrateAsync(Db, job, ct);

        await Services.GetRequiredService<ResetJobStateHandler>().HandleAsync(new ResetJobStateCommand(job), ct);

        var ev = await ReadSingleEventAsync(job.JobId, EventCode.JobStateReset, ct);
        Assert.Equal(new JobRef((await ReadJobAsync(job.JobId, ct)).JobRef).ToString(), ev.Actor);
        Assert.Null(ev.Details);
        Assert.Equal(0, ev.WorkerId);
    }

    [Fact(DisplayName = "Reset below Audit recording clears the rows but emits no event")]
    public async Task Reset_below_audit_recording_clears_rows_but_emits_no_event()
    {
        var ct = TestContext.Current.CancellationToken;

        var job = await EnqueueAsync(ct);
        await SeedSubstrateAsync(Db, job, ct);
        await SetEventRecordingAsync(Db, job.JobId, (byte)EventRecording.Failures, ct);

        await Services.GetRequiredService<ResetJobStateHandler>().HandleAsync(new ResetJobStateCommand(job), ct);

        await AssertSubstrateCountsAsync(Db, job.JobId, 0, ct);

        Assert.Equal(0, await CountEventsAsync(job.JobId, EventCode.JobStateReset, ct));
    }

    [Fact(DisplayName = "A reset from an attempt that no longer holds the job is refused and clears nothing")]
    public async Task Reset_from_a_superseded_attempt_clears_nothing()
    {
        var ct = TestContext.Current.CancellationToken;

        var job = await EnqueueAsync(ct);
        await SeedSubstrateAsync(Db, job, ct);
        var next = await ExecutionFenceStaging.ExecutingAsync(Db, job.JobId, ct, executionNumber: job.ExecutionNumber + 1);

        await Assert.ThrowsAsync<ExecutionFencedException>(() =>
            Services.GetRequiredService<ResetJobStateHandler>().HandleAsync(new ResetJobStateCommand(job), ct)
        );

        await AssertSubstrateCountsAsync(Db, job.JobId, 1, ct);
        Assert.Equal(0, await CountEventsAsync(job.JobId, EventCode.JobStateReset, ct));
        Assert.Equal(next.ExecutionNumber, (await ReadJobAsync(job.JobId, ct)).ExecutionNumber);
    }

    [Fact(DisplayName = "A reset passes a checkpoint another transaction holds and clears the rest")]
    public async Task Reset_passes_a_checkpoint_another_transaction_holds()
    {
        Assert.SkipWhen(
            Db.Provider == DbProvider.Sqlite,
            "SQLite runs one writer at a time, so no transaction holds a checkpoint while the reset runs."
        );
        var ct = TestContext.Current.CancellationToken;
        var job = await EnqueueAsync(ct);
        await SeedSubstrateAsync(Db, job, ct);

        // Stands for a transaction that holds a checkpoint's row and not the job's row, as a child's restart holds its parent's
        // latch on PostgreSQL.
        await using var holder = await Db.OpenConnectionAsync(ct);
        await using var hold = await holder.BeginTransactionAsync(ct);
        await using (var lockRow = holder.CreateCommand())
        {
            lockRow.Transaction = hold;
            var row = $"job_id = @id AND checkpoint_kind_code = {(byte)CheckpointKind.Signal} AND checkpoint_name = 's.test'";
            lockRow.CommandText =
                Db.Provider == DbProvider.SqlServer
                    ? $"SELECT checkpoint_name FROM {Db.Qualify("checkpoints")} WITH (UPDLOCK, ROWLOCK) WHERE {row}"
                    : $"SELECT checkpoint_name FROM {Db.Qualify("checkpoints")} WHERE {row} FOR UPDATE";
            var p = lockRow.CreateParameter();
            p.ParameterName = "@id";
            p.Value = job.JobId;
            lockRow.Parameters.Add(p);
            Assert.Equal("s.test", await lockRow.ExecuteScalarAsync(ct));
        }

        await Services
            .GetRequiredService<ResetJobStateHandler>()
            .HandleAsync(new ResetJobStateCommand(job), ct)
            .WaitAsync(SpecWaits.Gate, ct);
        await hold.RollbackAsync(ct);

        Assert.Equal([CheckpointKind.Signal], await KindsLeftAsync(job.JobId, ct));
        Assert.Equal(0, await Db.From<StepEntity>().Where(a => a.JobId == job.JobId).CountAsync(ct));
    }

    [Theory(DisplayName = "A reset clears a signal or a child latch that the repeated completion of an older attempt holds")]
    [InlineData(CheckpointKind.Signal)]
    [InlineData(CheckpointKind.Child)]
    public async Task Reset_clears_a_checkpoint_the_repeated_completion_of_an_older_attempt_holds(CheckpointKind kind)
    {
        Assert.SkipWhen(
            Db.Provider == DbProvider.Sqlite,
            "SQLite runs one writer at a time, so no completion is open while the reset runs."
        );
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var workerId = await ChaosSpecHelpers.WorkerIdAsync(Db, ns, ct);
        var execution = Services.GetRequiredService<ExecutionOperations>();
        var signals = Services.GetRequiredService<SignalsOperations>();

        async Task<ClaimedJob> ClaimAsync(long jobId) =>
            Assert.Single(await execution.ClaimJobAsync(ns, workerId, ClaimedAttempt.LeaseTtlSeconds, jobId, ct));
        Task<WaitJobSignalResponse> WaitAsync(ExecutionFence fence) => signals.WaitJobSignalAsync(fence, kind, "go", null, null, ct);

        // A batch takes its jobs_state rows in job id order: the held job is the higher id, so the batch stops after it has
        // passed the resetting job's row, holding that job's checkpoint where its server reads one first.
        var request = new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3)));
        long[] ids = [(await Jobs.EnqueueAsync(request, ct)).JobId, (await Jobs.EnqueueAsync(request, ct)).JobId];
        var held = await ClaimAsync(ids.Max());
        var first = await ClaimAsync(ids.Min());

        // Attempt 1 waits and lands Suspended, a raise wakes the job, and attempt 2 reads the checkpoint.
        var firstWait = await WaitAsync(new ExecutionFence(first.JobId, first.ExecutionNumber, workerId));
        Assert.Equal(WaitJobSignalOutcomeCode.SuspendPending, firstWait.Outcome);
        var suspension = CompletionTestOps.Landing(first) with
        {
            EventCode = EventCode.JobExecutionYielded,
            RescheduleEventCode = EventCode.JobSuspended,
            WaitSignalName = "go",
        };
        var suspended = await execution.CompleteAsync(workerId, suspension, ct);
        Assert.Equal((CompleteExecutionsAction.Completed, (byte?)JobStatus.Suspended), (suspended.Action, suspended.FinalJobStatusCode));
        var input = new JobControlInput(null, EventReason.SignalReleased, null);
        var raised = await signals.RaiseJobSignalAsync(
            new RaiseJobSignalCheckpoint(first.JobId, kind, "go", JobPayloadFormat.Json.Id, "\"old\""u8.ToArray(), input),
            ct
        );
        Assert.Equal((ControlAction.Applied, (JobStatus?)JobStatus.Ready), (raised.Action, raised.Status));
        var second = await ClaimAsync(first.JobId);
        Assert.Equal(first.ExecutionNumber + 1, second.ExecutionNumber);
        var secondFence = new ExecutionFence(second.JobId, second.ExecutionNumber, workerId);
        Assert.Equal(WaitJobSignalOutcomeCode.ContinueSet, (await WaitAsync(secondFence)).Outcome);

        // Attempt 1's completion is sent again, in one batch with a job whose row another transaction holds.
        await using var holder = await Db.OpenConnectionAsync(ct);
        await using var hold = await holder.BeginTransactionAsync(ct);
        await JobRowLock.TakeAsync(Db, hold, "jobs_state", held.JobId, noWait: false, ct);
        var batch = execution.CompleteExecutionsAsync(
            new CompleteExecutionsCommand(workerId, [suspension, CompletionTestOps.Landing(held)]),
            ct
        );
        await LockWaitProbe.WaitAsync(Db, "complete_executions", LockWait.Row, batch, hold, ct);

        var reset = Services.GetRequiredService<ResetJobStateHandler>().HandleAsync(new ResetJobStateCommand(secondFence), ct);
        if (Db.Provider == DbProvider.SqlServer)
        {
            // The batch holds the checkpoint's named lock, so the reset waits for it. A reset that takes no such lock returns
            // at once and leaves the checkpoint, which the last assertions report.
            try
            {
                await LockWaitProbe.WaitAsync(Db, "@reset_count", LockWait.ApplicationLock, reset, hold, ct);
            }
            catch (InvalidOperationException) when (reset.IsCompletedSuccessfully) { }
        }
        else
        {
            // PostgreSQL's batch holds no checkpoint of an attempt that lost its job, so the reset waits for nothing.
            await reset.WaitAsync(SpecWaits.Gate, ct);
        }
        Assert.False(batch.IsCompleted, "the batch finished while another transaction held one of its rows");
        await hold.RollbackAsync(ct);

        var answers = (await batch.WaitAsync(SpecWaits.Gate, ct)).Rows.ToDictionary(r => r.JobId, r => (r.Action, r.FinalJobStatusCode));
        Assert.Equal((CompleteExecutionsAction.Completed, (byte?)JobStatus.Succeeded), answers[held.JobId]);
        Assert.Equal((CompleteExecutionsAction.AlreadyTerminal, (byte?)JobStatus.Executing), answers[second.JobId]);
        Assert.Equal(1, (await reset.WaitAsync(SpecWaits.Gate, ct)).ResetCount);

        var left = await KindsLeftAsync(second.JobId, ct);
        var waitAfterReset = await WaitAsync(secondFence);
        Assert.Multiple(
            () => Assert.Empty(left),
            () => Assert.Equal((WaitJobSignalOutcomeCode.SuspendPending, null), (waitAfterReset.Outcome, Text(waitAfterReset.Value)))
        );

        static string? Text(byte[]? value) => value is null ? null : System.Text.Encoding.UTF8.GetString(value);
    }

    private async Task<IEnumerable<CheckpointKind>> KindsLeftAsync(long jobId, CancellationToken ct) =>
        (
            await Db.From<CheckpointEntity>()
                .Where(c => c.JobId == jobId && c.Kind != CheckpointKind.Firing && c.Kind != CheckpointKind.Reset)
                .ToListAsync(ct)
        ).Select(c => c.Kind);

    // A job staged Executing, as a claim leaves it, so its handler-only writes pass the execution fence.
    private async Task<ExecutionFence> EnqueueAsync(CancellationToken ct)
    {
        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3))),
            ct
        );
        return await ExecutionFenceStaging.ExecutingAsync(Db, enqueued.JobId, ct);
    }

    // Populates every substrate table for one job: variable/timer/signal via their operations,
    // step and the firing envelope via a direct insert (no op surface creates either mid-handler).
    private async Task SeedSubstrateAsync(IDbSession db, ExecutionFence job, CancellationToken ct)
    {
        await db.ExecuteRawAsync(
            "INSERT INTO {schema}.checkpoints (job_id, checkpoint_kind_code, checkpoint_name, checkpoint_status_code, value_format_id, value)"
                + " VALUES (@p_job_id, @p_kind, @p_name, @p_status, 1, @p_value)",
            ct,
            ("@p_job_id", job.JobId),
            ("@p_kind", (byte)CheckpointKind.Firing),
            ("@p_name", "sys.firing"),
            ("@p_status", (byte)CheckpointStatus.Pending),
            ("@p_value", "{}"u8.ToArray())
        );
        var execution = Services.GetRequiredService<ExecutionOperations>();
        await CheckpointAccess.SetAsync(execution, job, CheckpointKind.Variable, "v.test", JobPayload.Json("x"), ct);
        await execution.ArmOrConsumeJobSleepTimerAsync(new ArmOrConsumeJobSleepTimerCommand(job, "t.test", 60, null), ct);
        await Services
            .GetRequiredService<SignalsOperations>()
            .RaiseJobSignalAsync(
                new RaiseJobSignalCheckpoint(job.JobId, CheckpointKind.Signal, "s.test", 0, null, new JobControlInput("op", null, "seed")),
                ct
            );

        await db.ExecuteRawAsync(
            "INSERT INTO {schema}.steps (job_id, step_name, step_status_code, result_format_id, started_execution_number)"
                + " VALUES (@p_job_id, @p_name, @p_state, 0, 1)",
            ct,
            ("@p_job_id", job.JobId),
            ("@p_name", "a.test"),
            ("@p_state", (byte)StepStatus.Succeeded)
        );
    }

    private static async Task AssertSubstrateCountsAsync(IDbSession db, long jobId, int expected, CancellationToken ct)
    {
        // One checkpoint per seeded kind (variable, timer, signal); expected scales per kind.
        Assert.Equal(
            expected,
            await db.From<CheckpointEntity>().Where(c => c.JobId == jobId && c.Kind == CheckpointKind.Variable).CountAsync(ct)
        );
        Assert.Equal(
            expected,
            await db.From<CheckpointEntity>().Where(c => c.JobId == jobId && c.Kind == CheckpointKind.Timer).CountAsync(ct)
        );
        Assert.Equal(
            expected,
            await db.From<CheckpointEntity>().Where(c => c.JobId == jobId && c.Kind == CheckpointKind.Signal).CountAsync(ct)
        );
        Assert.Equal(expected, await db.From<StepEntity>().Where(a => a.JobId == jobId).CountAsync(ct));
    }

    private static Task SetEventRecordingAsync(IDbSession db, long jobId, byte eventRecording, CancellationToken ct) =>
        db.ExecuteRawAsync(
            "UPDATE {schema}.jobs SET event_recording_code = @p_level WHERE job_id = @p_id",
            ct,
            ("@p_level", eventRecording),
            ("@p_id", jobId)
        );
}
