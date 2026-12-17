using System.Data.Common;
using System.Globalization;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Signals;

/// <summary>Conformance for the engine's wait decision on one checkpoint: arm and suspend, continue on Set, or time out once the stored expiry passes.</summary>
[ConformanceSpec(
    "wait-job-signal.decision",
    "A wait arms its checkpoint once and answers suspend, continue, or timed out",
    Area = "Signals",
    Contract = "Wait arms a Pending checkpoint once, continues with a Set one's payload, and answers TimedOut past a stored expiry or at once when first armed past an instant."
)]
[Deploys("job-wait-signal")]
public sealed class WaitJobSignalSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<WaitJobSignalSpec>>
{
    // A fact holds an open raise or wait on a checkpoint row until another verb waits on it, which would stall any spec that scans checkpoints.
    protected override bool OwnSchema => true;

    private SignalsOperations Signals => Services.GetRequiredService<SignalsOperations>();

    // The wait of the execution EnqueueAsync stages, bounded by a length or by an instant.
    private Task<WaitJobSignalResponse> WaitAsync(long jobId, string name, int? timeoutSeconds, CancellationToken ct) =>
        Signals.WaitJobSignalAsync(Staged(jobId), CheckpointKind.Signal, name, timeoutSeconds, dueAtUtc: null, ct);

    private Task<WaitJobSignalResponse> WaitUntilAsync(long jobId, string name, DateTime dueAtUtc, CancellationToken ct) =>
        Signals.WaitJobSignalAsync(Staged(jobId), CheckpointKind.Signal, name, timeoutSeconds: null, dueAtUtc, ct);

    private static ExecutionFence Staged(long jobId) => new(jobId, 1, JobStateStaging.StagedWorkerId);

    // DB now cut to whole seconds, so the instant a test arms survives every provider's stored precision unchanged.
    private async Task<DateTime> DbNowAsync(CancellationToken ct)
    {
        var now = await Services.GetRequiredService<IActaClock>().GetUtcNowAsync(ct);
        return new DateTime(now.Ticks - (now.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc);
    }

    private async Task<CheckpointEntity> ReadCheckpointAsync(long jobId, CheckpointKind kind, string name, CancellationToken ct) =>
        Assert.Single(
            await Db.From<CheckpointEntity>().Where(c => c.JobId == jobId && c.Kind == kind && c.CheckpointName == name).ToListAsync(ct)
        );

    // A job staged Executing, as a claim leaves it, so the wait passes the execution fence.
    private async Task<long> EnqueueAsync(CancellationToken ct) =>
        (
            await ExecutionFenceStaging.ExecutingAsync(
                Db,
                (await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal", JobPayload.None), ct)).JobId,
                ct
            )
        ).JobId;

    [Fact(DisplayName = "A first wait arms a Pending checkpoint and answers SuspendPending without touching the job")]
    public async Task First_wait_arms_a_pending_checkpoint()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobId = await EnqueueAsync(ct);
        var before = await ReadJobAsync(jobId, ct);

        var decision = await WaitAsync(jobId, "go", null, ct);

        Assert.Equal(WaitJobSignalOutcomeCode.SuspendPending, decision.Outcome);
        Assert.Null(decision.Value);
        var checkpoint = await ReadCheckpointAsync(jobId, CheckpointKind.Signal, "go", ct);
        Assert.Equal(CheckpointStatus.Pending, checkpoint.Status);
        Assert.Null(checkpoint.DueAtUtc);

        // The decision is the caller's to act on: the wait itself never moves the job.
        var after = await ReadJobAsync(jobId, ct);
        Assert.Equal(before.Status, after.Status);
        Assert.Equal(before.Version, after.Version);
    }

    [Fact(DisplayName = "A repeat wait while Pending answers SuspendPending and leaves the checkpoint untouched")]
    public async Task Repeat_wait_is_idempotent()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobId = await EnqueueAsync(ct);
        await WaitAsync(jobId, "go", null, ct);
        var armed = await ReadCheckpointAsync(jobId, CheckpointKind.Signal, "go", ct);

        Assert.Equal(WaitJobSignalOutcomeCode.SuspendPending, (await WaitAsync(jobId, "go", null, ct)).Outcome);

        var checkpoint = await ReadCheckpointAsync(jobId, CheckpointKind.Signal, "go", ct);
        Assert.Equal(armed.Version, checkpoint.Version);
        Assert.Equal(CheckpointStatus.Pending, checkpoint.Status);
    }

    [Fact(DisplayName = "A wait on a Set checkpoint continues with the stored payload")]
    public async Task Set_checkpoint_continues_with_its_payload()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobId = await EnqueueAsync(ct);
        var payload = JobPayload.Json(new ReviewDecision(true, "approved"));
        await Jobs.RaiseSignalAsync(JobLookup.ById(jobId), "review", payload, ct: ct);

        var decision = await WaitAsync(jobId, "review", 60, ct);

        Assert.Equal(WaitJobSignalOutcomeCode.ContinueSet, decision.Outcome);
        Assert.Equal(payload.Format.Id, decision.ValueFormatId);
        Assert.Equal(payload.Data.ToArray(), decision.Value);
    }

    [Fact(DisplayName = "A signal raised before the stored expiry continues the wait that reads it after the expiry")]
    public async Task A_raise_before_the_expiry_wins_however_late_it_is_read()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobId = await EnqueueAsync(ct);
        await WaitAsync(jobId, "review", 60, ct);
        var payload = JobPayload.Json(new ReviewDecision(true, "just in time"));
        Assert.Equal(ControlAction.Applied, (await Jobs.RaiseSignalAsync(JobLookup.ById(jobId), "review", payload, ct: ct)).Action);
        var past = DateTime.UtcNow.AddMinutes(-1);
        await Db.From<CheckpointEntity>()
            .Where(c => c.JobId == jobId && c.Kind == CheckpointKind.Signal && c.CheckpointName == "review")
            .UpdateOnlyAsync(() => new CheckpointEntity { DueAtUtc = past }, ct);

        var decision = await WaitAsync(jobId, "review", 60, ct);

        Assert.Equal(WaitJobSignalOutcomeCode.ContinueSet, decision.Outcome);
        Assert.Equal(payload.Data.ToArray(), decision.Value);
        Assert.Equal(CheckpointStatus.Set, (await ReadCheckpointAsync(jobId, CheckpointKind.Signal, "review", ct)).Status);
        Assert.Equal(0, await CountEventsAsync(jobId, EventCode.JobWaitExpired, ct));
    }

    [Fact(DisplayName = "A bounded wait stores its expiry once, and a later wait neither moves nor clears it")]
    public async Task Expiry_is_armed_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobId = await EnqueueAsync(ct);
        var clock = Services.GetRequiredService<IActaClock>();

        var start = await clock.GetUtcNowAsync(ct);
        await WaitAsync(jobId, "go", 60, ct);
        var end = await clock.GetUtcNowAsync(ct);
        var due = Assert.IsType<DateTime>((await ReadCheckpointAsync(jobId, CheckpointKind.Signal, "go", ct)).DueAtUtc);
        Assert.InRange(due, start.AddSeconds(59), end.AddSeconds(61));

        await WaitAsync(jobId, "go", 3600, ct);
        await WaitAsync(jobId, "go", null, ct);

        Assert.Equal(due, (await ReadCheckpointAsync(jobId, CheckpointKind.Signal, "go", ct)).DueAtUtc);
    }

    [Fact(DisplayName = "Once the stored expiry passes the checkpoint turns Expired and every later wait answers TimedOut")]
    public async Task Passed_expiry_times_out_for_good()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobId = await EnqueueAsync(ct);
        await WaitAsync(jobId, "go", 60, ct);
        var past = DateTime.UtcNow.AddMinutes(-1);
        await Db.From<CheckpointEntity>()
            .Where(c => c.JobId == jobId && c.Kind == CheckpointKind.Signal && c.CheckpointName == "go")
            .UpdateOnlyAsync(() => new CheckpointEntity { DueAtUtc = past }, ct);

        Assert.Equal(WaitJobSignalOutcomeCode.TimedOut, (await WaitAsync(jobId, "go", 60, ct)).Outcome);
        Assert.Equal(CheckpointStatus.Expired, (await ReadCheckpointAsync(jobId, CheckpointKind.Signal, "go", ct)).Status);
        Assert.Equal(WaitJobSignalOutcomeCode.TimedOut, (await WaitAsync(jobId, "go", null, ct)).Outcome);

        // The expiry reaches the timeline once, naming the signal and its stored deadline; the replay adds nothing.
        var expired = await ReadSingleEventAsync(jobId, EventCode.JobWaitExpired, ct);
        Assert.Equal("The wait for signal 'go' expired.", expired.EventMessage);
        Assert.Equal(("signal", "go"), (EventDetail(expired, "kind"), EventDetail(expired, "name")));
        var due = DateTime.Parse(EventDetail(expired, "dueAtUtc")!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);
        Assert.InRange(due, past.AddSeconds(-1), past.AddSeconds(1));
    }

    [Fact(DisplayName = "A wait bounded by an instant stores that instant, and a later instant neither moves nor clears it")]
    public async Task Instant_bound_is_armed_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobId = await EnqueueAsync(ct);
        var due = (await DbNowAsync(ct)).AddMinutes(10);

        Assert.Equal(WaitJobSignalOutcomeCode.SuspendPending, (await WaitUntilAsync(jobId, "go", due, ct)).Outcome);
        Assert.Equal(due, (await ReadCheckpointAsync(jobId, CheckpointKind.Signal, "go", ct)).DueAtUtc);

        Assert.Equal(WaitJobSignalOutcomeCode.SuspendPending, (await WaitUntilAsync(jobId, "go", due.AddHours(1), ct)).Outcome);
        Assert.Equal(due, (await ReadCheckpointAsync(jobId, CheckpointKind.Signal, "go", ct)).DueAtUtc);
    }

    [Fact(DisplayName = "A checkpoint first armed at or past its instant is armed Expired and answers TimedOut at once")]
    public async Task Passed_instant_times_out_without_suspending()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobId = await EnqueueAsync(ct);
        var past = (await DbNowAsync(ct)).AddMinutes(-1);

        Assert.Equal(WaitJobSignalOutcomeCode.TimedOut, (await WaitUntilAsync(jobId, "go", past, ct)).Outcome);
        Assert.Equal(CheckpointStatus.Expired, (await ReadCheckpointAsync(jobId, CheckpointKind.Signal, "go", ct)).Status);

        // An unbounded Pending checkpoint takes a passed instant the same way, so a member armed without a bound times out too.
        await WaitAsync(jobId, "later", null, ct);
        Assert.Equal(WaitJobSignalOutcomeCode.TimedOut, (await WaitUntilAsync(jobId, "later", past, ct)).Outcome);
        Assert.Equal(CheckpointStatus.Expired, (await ReadCheckpointAsync(jobId, CheckpointKind.Signal, "later", ct)).Status);
        Assert.Equal(2, await CountEventsAsync(jobId, EventCode.JobWaitExpired, ct));
    }

    [Fact(DisplayName = "A raise that waited for the job while a wait expired leaves the Expired checkpoint as it is")]
    public async Task A_raise_queued_behind_an_expiring_wait_does_not_revive_it()
    {
        // SQL Server's raise takes the checkpoint's own lock before it reads, and SQLite runs one writer at a time; on
        // PostgreSQL the raise waits for the job row the expiring wait holds, and reads the checkpoint under it.
        Assert.SkipUnless(Db.Provider == DbProvider.Postgres, "Only PostgreSQL's raise waits on the job row.");
        var ct = TestContext.Current.CancellationToken;
        var jobId = await EnqueueAsync(ct);

        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var waiter = await connection.BeginTransactionAsync(ct);
        await WaitHeldAsync(waiter, jobId, CheckpointKind.Signal, "go", ct);

        var raise = Services
            .GetRequiredService<SignalsOperations>()
            .RaiseJobSignalAsync(
                new RaiseJobSignalCheckpoint(
                    jobId,
                    CheckpointKind.Signal,
                    "go",
                    JobPayloadFormat.None.Id,
                    null,
                    new JobControlInput(null, EventReason.SignalReleased, null)
                ),
                ct
            );
        await LockWaitProbe.WaitAsync(Db, "raise_job_signal", LockWait.Row, raise, waiter, ct);
        await waiter.CommitAsync(ct);
        await raise;

        Assert.Equal(CheckpointStatus.Expired, (await ReadCheckpointAsync(jobId, CheckpointKind.Signal, "go", ct)).Status);
        Assert.Equal(WaitJobSignalOutcomeCode.TimedOut, (await WaitAsync(jobId, "go", null, ct)).Outcome);
    }

    [Theory(DisplayName = "A wait that waited for a raise continues with the raised signal, armed before or not")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_wait_queued_behind_a_raise_continues(bool armed)
    {
        SkipOnSqlite();
        var ct = TestContext.Current.CancellationToken;
        var jobId = await EnqueueAsync(ct);
        if (armed)
        {
            Assert.Equal(WaitJobSignalOutcomeCode.SuspendPending, (await WaitAsync(jobId, "go", null, ct)).Outcome);
        }

        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var raise = await connection.BeginTransactionAsync(ct);
        await RaiseHeldAsync(raise, jobId, ct);

        var wait = WaitAsync(jobId, "go", null, ct);
        await LockWaitProbe.WaitAsync(Db, "wait_job_signal", CheckpointLockWait, wait, raise, ct);
        await raise.CommitAsync(ct);

        Assert.Equal(WaitJobSignalOutcomeCode.ContinueSet, (await wait).Outcome);
        Assert.Equal(CheckpointStatus.Set, (await ReadCheckpointAsync(jobId, CheckpointKind.Signal, "go", ct)).Status);
    }

    [Fact(DisplayName = "A suspending landing that waited for a raise of its signal lands the job Ready")]
    public async Task A_suspending_landing_queued_behind_a_raise_lands_ready()
    {
        SkipOnSqlite();
        var ct = TestContext.Current.CancellationToken;
        var jobId = await EnqueueAsync(ct);
        Assert.Equal(WaitJobSignalOutcomeCode.SuspendPending, (await WaitAsync(jobId, "go", null, ct)).Outcome);

        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var raise = await connection.BeginTransactionAsync(ct);
        await RaiseHeldAsync(raise, jobId, ct);

        var landing = Services
            .GetRequiredService<ExecutionOperations>()
            .CompleteAsync(JobStateStaging.StagedWorkerId, SuspendedOn(jobId, "go"), ct);
        await LockWaitProbe.WaitAsync(Db, "complete_executions", CheckpointLockWait, landing, raise, ct);
        await raise.CommitAsync(ct);

        Assert.Equal(
            (CompleteExecutionsAction.Completed, (byte?)JobStatus.Ready),
            ((await landing).Action, (await landing).FinalJobStatusCode)
        );
        Assert.Equal(JobStatus.Ready, (await ReadJobAsync(jobId, ct)).Status);
    }

    [Fact(DisplayName = "A child landing that waited for its parent while the parent's wait on it expired leaves the latch Expired")]
    public async Task A_landing_queued_behind_an_expiring_child_wait_does_not_revive_it()
    {
        SkipOnSqlite();
        var ct = TestContext.Current.CancellationToken;
        var parentId = await EnqueueAsync(ct);
        var child = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "job-wait-signal", JobPayload.None, ParentJobId: parentId),
            ct
        );
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var worker = await ChaosSpecHelpers.WorkerIdAsync(Db, ns, ct);
        var execution = Services.GetRequiredService<ExecutionOperations>();
        var claimed = Assert.Single(await execution.ClaimJobAsync(ns, worker, ClaimedAttempt.LeaseTtlSeconds, child, ct));
        var latch = RaiseChildLatch.Name(child.JobRef.Value);

        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var waiter = await connection.BeginTransactionAsync(ct);
        await WaitHeldAsync(waiter, parentId, CheckpointKind.Child, latch, ct);

        var landing = execution.CompleteAsync(worker, CompletionTestOps.Landing(claimed), ct);
        await LockWaitProbe.WaitAsync(Db, "complete_executions", CheckpointLockWait, landing, waiter, ct);
        await waiter.CommitAsync(ct);

        Assert.Equal(CompleteExecutionsAction.Completed, (await landing).Action);
        Assert.Equal(CheckpointStatus.Expired, (await ReadCheckpointAsync(parentId, CheckpointKind.Child, latch, ct)).Status);
    }

    [Fact(DisplayName = "A child that lands while its parent arms the wait on it and suspends releases the parent, with no deadlock")]
    public async Task A_landing_and_the_suspension_that_waits_on_it_do_not_deadlock()
    {
        // A share lock on the parent's row stops the landing and the suspension and lets the wait through, which only
        // PostgreSQL's fence allows: the landing finds no latch, the wait then stores it, and the suspension reads it.
        Assert.SkipUnless(
            Db.Provider == DbProvider.Postgres && IntegrationConfig.PostgresServer == PgServer.PostgreSql,
            "Only PostgreSQL lets a wait pass a landing queued on the parent's row."
        );
        var ct = TestContext.Current.CancellationToken;
        var parentId = await EnqueueAsync(ct);
        var child = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "job-wait-signal", JobPayload.None, ParentJobId: parentId),
            ct
        );
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var worker = await ChaosSpecHelpers.WorkerIdAsync(Db, ns, ct);
        var execution = Services.GetRequiredService<ExecutionOperations>();
        var claimed = Assert.Single(await execution.ClaimJobAsync(ns, worker, ClaimedAttempt.LeaseTtlSeconds, child, ct));
        var latch = RaiseChildLatch.Name(child.JobRef.Value);

        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var holder = await connection.BeginTransactionAsync(ct);
        await using (var share = connection.CreateCommand())
        {
            share.Transaction = holder;
            share.CommandText = $"SELECT job_id FROM {Db.Qualify("jobs_state")} WHERE job_id = {parentId} FOR SHARE";
            Assert.NotNull(await share.ExecuteScalarAsync(ct));
        }

        var completions = Db.Qualify("complete_executions");
        var landing = execution.CompleteAsync(worker, CompletionTestOps.Landing(claimed), ct);
        await LockWaitProbe.WaitAsync(Db, completions, LockWait.Row, landing, holder, ct);
        var wait = await Signals.WaitJobSignalAsync(Staged(parentId), CheckpointKind.Child, latch, null, dueAtUtc: null, ct);
        Assert.Equal(WaitJobSignalOutcomeCode.SuspendPending, wait.Outcome);
        var suspension = execution.CompleteAsync(JobStateStaging.StagedWorkerId, SuspendedOn(parentId, latch), ct);
        await LockWaitProbe.WaitAsync(Db, completions, LockWait.Row, sessions: 2, suspension, ct);
        await holder.CommitAsync(ct);

        Assert.Equal(CompleteExecutionsAction.Completed, (await landing).Action);
        Assert.Equal(CompleteExecutionsAction.Completed, (await suspension).Action);
        Assert.Equal(CheckpointStatus.Set, (await ReadCheckpointAsync(parentId, CheckpointKind.Child, latch, ct)).Status);
        Assert.Equal(JobStatus.Ready, (await ReadJobAsync(parentId, ct)).Status);
    }

    [Fact(DisplayName = "A Set checkpoint of another kind does not satisfy a wait of the same name")]
    public async Task Checkpoints_are_keyed_by_kind()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobId = await EnqueueAsync(ct);
        var input = new JobControlInput(null, EventReason.SignalReleased, null);
        await Signals.RaiseJobSignalAsync(new RaiseJobSignalCheckpoint(jobId, CheckpointKind.Child, "go", 0, null, input), ct);

        Assert.Equal(WaitJobSignalOutcomeCode.SuspendPending, (await WaitAsync(jobId, "go", null, ct)).Outcome);
        Assert.Equal(CheckpointStatus.Set, (await ReadCheckpointAsync(jobId, CheckpointKind.Child, "go", ct)).Status);
    }

    // SQL Server takes a checkpoint's own lock before the job row's, so a call queued on a held checkpoint waits there.
    private LockWait CheckpointLockWait => Db.Provider == DbProvider.SqlServer ? LockWait.ApplicationLock : LockWait.Row;

    // The staged attempt's landing as the worker writes it after a wait on the named checkpoint suspended the handler.
    private static CompleteExecutionsValues SuspendedOn(long jobId, string name) =>
        new(
            jobId,
            1,
            true,
            JobPayloadFormat.None.Id,
            ReadOnlyMemory<byte>.Empty,
            EventCode.JobExecutionYielded,
            null,
            null,
            null,
            null,
            null,
            null
        )
        {
            RescheduleEventCode = EventCode.JobSuspended,
            WaitSignalName = name,
        };

    private void SkipOnSqlite() =>
        Assert.SkipWhen(Db.Provider == DbProvider.Sqlite, "SQLite runs one writer at a time, so no call runs while another holds the job.");

    // The staged attempt's wait, armed at an instant already past on the caller's open transaction: it inserts its
    // checkpoint Expired and holds the job's row to commit.
    private async Task WaitHeldAsync(DbTransaction waiter, long jobId, CheckpointKind kind, string name, CancellationToken ct)
    {
        await using var cmd = waiter.Connection!.CreateCommand();
        cmd.Transaction = waiter;
        cmd.CommandText =
            Db.Provider == DbProvider.SqlServer
                ? $"EXEC {Db.Qualify("wait_job_signal")} @p_job_id = {jobId}, @p_execution_number = 1, "
                    + $"@p_leased_by_worker_id = {JobStateStaging.StagedWorkerId}, @p_checkpoint_kind_code = {(byte)kind}, "
                    + $"@p_checkpoint_name = '{name}', @p_timeout_seconds = NULL, @p_due_at_utc = '2000-01-01T00:00:00'"
                : $"SELECT outcome_code FROM {Db.Qualify("wait_job_signal")}({jobId}::bigint, 1, {JobStateStaging.StagedWorkerId}, "
                    + $"{(byte)kind}::smallint, '{name}'::varchar, NULL::int, now() - interval '1 minute')";
        Assert.Equal(
            (short)WaitJobSignalOutcomeCode.TimedOut,
            Convert.ToInt16(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture)
        );
    }

    // A raise of the signal "go" on the caller's open transaction, which then holds the checkpoint and the job row to commit.
    private async Task RaiseHeldAsync(DbTransaction raise, long jobId, CancellationToken ct)
    {
        await using var cmd = raise.Connection!.CreateCommand();
        cmd.Transaction = raise;
        cmd.CommandText =
            Db.Provider == DbProvider.SqlServer
                ? $"EXEC {Db.Qualify("raise_job_signal")} @p_job_id = {jobId}, @p_checkpoint_kind_code = 20, @p_checkpoint_name = 'go', "
                    + "@p_value_format_id = 0, @p_value = NULL, @p_event_message = NULL, @p_actor = 'tester', @p_details_format_id = 0, "
                    + "@p_details = NULL, @p_child_job_ref = NULL, @p_child_status = NULL"
                : $"SELECT action FROM {Db.Qualify("raise_job_signal")}({jobId}::bigint, 20 /* CheckpointKind.Signal */::smallint, "
                    + "'go'::varchar, 0::smallint, NULL::bytea, NULL::varchar, 'tester'::varchar, 0::smallint, NULL::bytea, NULL::uuid, NULL::smallint)";
        Assert.Equal((short)ControlAction.Applied, Convert.ToInt16(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture));
    }
}
