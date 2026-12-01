using System.Data.Common;
using System.Globalization;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Execution;

/// <summary>Conformance for <c>arm_or_consume_job_sleep_timer</c>, the durable timer behind <c>ctx.SleepAsync</c>.</summary>
[ConformanceSpec(
    "arm-or-consume-job-sleep-timer.decision",
    "A sleep arms one durable timer, suspends until it is due, then consumes it",
    Area = "Execution",
    Contract = "A sleep arms one Pending timer and suspends on its stored instant until that passes, then consumes it once and continues on every later entry."
)]
[Deploys("add-numbers")]
public sealed class ArmOrConsumeJobSleepTimerSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<ArmOrConsumeJobSleepTimerSpec>>
{
    // A fact holds a steps row, or an open arm's checkpoint, until a sleep waits on it, which would stall any spec that scans those tables.
    protected override bool OwnSchema => true;

    private const string TimerName = "t.nap";

    private ExecutionOperations Execution => Services.GetRequiredService<ExecutionOperations>();

    [Fact(DisplayName = "A first sleep arms a Pending timer at its due instant and suspends")]
    public async Task First_sleep_arms_a_pending_timer()
    {
        var ct = TestContext.Current.CancellationToken;
        var job = await StagedAsync(ct);
        var dbNow = await Services.GetRequiredService<IActaClock>().GetUtcNowAsync(ct);

        var armed = await SleepAsync(job, TimerName, delaySeconds: 600, ct);

        Assert.Equal(ArmOrConsumeJobSleepTimerOutcomeCode.Suspend, armed.Outcome);
        var due = Assert.NotNull(armed.DueAtUtc);
        Assert.InRange(due, dbNow.AddSeconds(599), dbNow.AddSeconds(660));

        var timer = Assert.Single(await TimersAsync(job.JobId, ct));
        Assert.Equal(TimerName, timer.CheckpointName);
        Assert.Equal(CheckpointStatusCode.Pending, timer.Status);
        Assert.Equal(due, timer.DueAtUtc);
    }

    [Fact(DisplayName = "Re-entering before the instant suspends on the stored instant, whatever delay the replay passes")]
    public async Task Re_entry_before_the_instant_keeps_the_stored_instant()
    {
        var ct = TestContext.Current.CancellationToken;
        var job = await StagedAsync(ct);
        var armed = await SleepAsync(job, TimerName, delaySeconds: 600, ct);

        var replayedDelay = await SleepAsync(job, TimerName, delaySeconds: 1200, ct);
        var replayedInstant = await Execution.ArmOrConsumeJobSleepTimerAsync(
            new ArmOrConsumeJobSleepTimerCommand(job, TimerName, null, DateTime.UtcNow.AddDays(1)),
            ct
        );

        Assert.Equal(armed, replayedDelay);
        Assert.Equal(armed, replayedInstant);
        var timer = Assert.Single(await TimersAsync(job.JobId, ct));
        Assert.Equal(armed.DueAtUtc, timer.DueAtUtc);
        Assert.Equal(0, timer.Version);
    }

    [Fact(DisplayName = "Re-entering after the instant consumes the timer, continues, and clears the executing job's run instant")]
    public async Task Re_entry_after_the_instant_consumes_the_timer()
    {
        var ct = TestContext.Current.CancellationToken;
        var job = await StartExecutingAsync(await EnqueueAsync(ct), ct);
        await SleepAsync(job, TimerName, delaySeconds: 600, ct);
        await MakeDueAsync(job.JobId, ct);
        var before = await ReadJobAsync(job.JobId, ct);

        var consumed = await SleepAsync(job, TimerName, delaySeconds: 600, ct);

        Assert.Equal(new ArmOrConsumeJobSleepTimerResponse(ArmOrConsumeJobSleepTimerOutcomeCode.Continue, null), consumed);
        var timer = Assert.Single(await TimersAsync(job.JobId, ct));
        Assert.Equal(CheckpointStatusCode.Consumed, timer.Status);
        Assert.Equal(1, timer.Version);

        var after = await ReadJobAsync(job.JobId, ct);
        Assert.Equal(JobStatusCode.Executing, after.Status);
        Assert.Null(after.NextRunAtUtc);
        Assert.Equal(before.Version + 1, after.Version);
    }

    [Fact(DisplayName = "A consumed timer continues on every later entry and is never armed again")]
    public async Task Consumed_timer_continues_without_writing()
    {
        var ct = TestContext.Current.CancellationToken;
        var job = await StagedAsync(ct);
        await SleepAsync(job, TimerName, delaySeconds: 600, ct);
        await MakeDueAsync(job.JobId, ct);
        Assert.Equal(ArmOrConsumeJobSleepTimerOutcomeCode.Continue, (await SleepAsync(job, TimerName, delaySeconds: 600, ct)).Outcome);
        var consumed = Assert.Single(await TimersAsync(job.JobId, ct));

        Assert.Equal(
            new ArmOrConsumeJobSleepTimerResponse(ArmOrConsumeJobSleepTimerOutcomeCode.Continue, null),
            await SleepAsync(job, TimerName, delaySeconds: 600, ct)
        );

        var after = Assert.Single(await TimersAsync(job.JobId, ct));
        Assert.Equal(CheckpointStatusCode.Consumed, after.Status);
        Assert.Equal(consumed.Version, after.Version);
    }

    [Fact(DisplayName = "A zero-length sleep or one whose resume instant has passed continues at once and arms nothing")]
    public async Task Sleep_that_is_already_due_arms_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var job = await StagedAsync(ct);

        var zero = await SleepAsync(job, "t.zero", delaySeconds: 0, ct);
        var past = await Execution.ArmOrConsumeJobSleepTimerAsync(
            new ArmOrConsumeJobSleepTimerCommand(job, "t.past", null, DateTime.UtcNow.AddMinutes(-1)),
            ct
        );

        Assert.Equal(new ArmOrConsumeJobSleepTimerResponse(ArmOrConsumeJobSleepTimerOutcomeCode.Continue, null), zero);
        Assert.Equal(new ArmOrConsumeJobSleepTimerResponse(ArmOrConsumeJobSleepTimerOutcomeCode.Continue, null), past);
        Assert.Empty(await TimersAsync(job.JobId, ct));
    }

    [Fact(DisplayName = "A second sleep under another name while one is pending is rejected and arms nothing")]
    public async Task Second_pending_sleep_is_rejected()
    {
        var ct = TestContext.Current.CancellationToken;
        var job = await StagedAsync(ct);
        Assert.Equal(ArmOrConsumeJobSleepTimerOutcomeCode.Suspend, (await SleepAsync(job, TimerName, delaySeconds: 600, ct)).Outcome);

        var rival = await SleepAsync(job, "t.rival", delaySeconds: 600, ct);

        Assert.Equal(new ArmOrConsumeJobSleepTimerResponse(ArmOrConsumeJobSleepTimerOutcomeCode.Reject, null), rival);
        Assert.Equal(TimerName, Assert.Single(await TimersAsync(job.JobId, ct)).CheckpointName);
    }

    [Fact(DisplayName = "A second sleep that waited for another's open arm is rejected and arms nothing")]
    public async Task A_sleep_queued_behind_an_arm_is_rejected()
    {
        SkipOnSqlite();
        var ct = TestContext.Current.CancellationToken;
        var job = await StagedAsync(ct);

        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var holder = await connection.BeginTransactionAsync(ct);
        Assert.Equal(ArmOrConsumeJobSleepTimerOutcomeCode.Suspend, await SleepOnAsync(connection, holder, job, TimerName, ct));
        var rival = SleepAsync(job, "t.rival", delaySeconds: 600, ct);
        await LockWaitProbe.WaitAsync(Db, "arm_or_consume_job_sleep_timer", LockWait.Row, rival, holder, ct);
        await holder.CommitAsync(ct);

        Assert.Equal(new ArmOrConsumeJobSleepTimerResponse(ArmOrConsumeJobSleepTimerOutcomeCode.Reject, null), await rival);
        Assert.Equal(TimerName, Assert.Single(await TimersAsync(job.JobId, ct)).CheckpointName);
    }

    [Fact(DisplayName = "A sleep that waited for another's consume arms its own timer")]
    public async Task A_sleep_queued_behind_a_consume_arms()
    {
        SkipOnSqlite();
        var ct = TestContext.Current.CancellationToken;
        var job = await StagedAsync(ct);
        await SleepAsync(job, TimerName, delaySeconds: 600, ct);
        await MakeDueAsync(job.JobId, ct);

        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var holder = await connection.BeginTransactionAsync(ct);
        Assert.Equal(ArmOrConsumeJobSleepTimerOutcomeCode.Continue, await SleepOnAsync(connection, holder, job, TimerName, ct));
        var next = SleepAsync(job, "t.next", delaySeconds: 600, ct);
        await LockWaitProbe.WaitAsync(Db, "arm_or_consume_job_sleep_timer", LockWait.Row, next, holder, ct);
        await holder.CommitAsync(ct);

        Assert.Equal(ArmOrConsumeJobSleepTimerOutcomeCode.Suspend, (await next).Outcome);
        var timers = (await TimersAsync(job.JobId, ct)).ToDictionary(t => t.CheckpointName, t => t.Status);
        Assert.Equal(CheckpointStatusCode.Consumed, timers[TimerName]);
        Assert.Equal(CheckpointStatusCode.Pending, timers["t.next"]);
    }

    [Fact(DisplayName = "A sleep that waited for a state reset arms its timer again")]
    public async Task A_sleep_queued_behind_a_reset_arms_again()
    {
        SkipOnSqlite();
        var ct = TestContext.Current.CancellationToken;
        var job = await StagedAsync(ct);
        await SleepAsync(job, TimerName, delaySeconds: 600, ct);
        Assert.Equal(StartJobStepOutcomeCode.Invoke, (await Execution.StartJobStepAsync(job, "charge", atMostOnce: false, ct)).Outcome);

        // The reset locks the job's row, then waits to delete the step a blocker holds.
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var blocker = await RowLockGate.HoldAsync(Db, connection, "steps", "job_id", job.JobId, ct);
        var reset = Services.GetRequiredService<JobsOperations>().ResetJobStateAsync(job, ct);
        var resetSql = Db.Provider == DbProvider.SqlServer ? "@p_execution_number" : "target AS";
        await LockWaitProbe.WaitAsync(Db, resetSql, LockWait.Row, reset, blocker, ct);
        var sleep = SleepAsync(job, TimerName, delaySeconds: 600, ct);
        await LockWaitProbe.WaitAsync(Db, "arm_or_consume_job_sleep_timer", LockWait.Row, sleep, ct);
        await blocker.RollbackAsync(ct);
        await reset;

        Assert.Equal(ArmOrConsumeJobSleepTimerOutcomeCode.Suspend, (await sleep).Outcome);
        var timer = Assert.Single(await TimersAsync(job.JobId, ct));
        Assert.Equal((TimerName, CheckpointStatusCode.Pending), (timer.CheckpointName, timer.Status));
        Assert.Empty(await Db.From<StepEntity>().Where(s => s.JobId == job.JobId).ToListAsync(ct));
    }

    private void SkipOnSqlite() =>
        Assert.SkipWhen(
            Db.Provider == DbProvider.Sqlite,
            "SQLite runs one writer at a time, so no sleep runs while another holds the job."
        );

    // The timer routine on the caller's open transaction, which then holds the job's row to commit.
    private async Task<ArmOrConsumeJobSleepTimerOutcomeCode> SleepOnAsync(
        DbConnection connection,
        DbTransaction transaction,
        ExecutionFence job,
        string name,
        CancellationToken ct
    )
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText =
            Db.Provider == DbProvider.SqlServer
                ? $"EXEC {Db.Qualify("arm_or_consume_job_sleep_timer")} @p_job_id = {job.JobId}, @p_execution_number = {job.ExecutionNumber}, "
                    + $"@p_leased_by_worker_id = {job.WorkerId}, @p_checkpoint_name = '{name}', @p_delay_seconds = 600"
                : $"SELECT outcome_code FROM {Db.Qualify("arm_or_consume_job_sleep_timer")}({job.JobId}::bigint, {job.ExecutionNumber}::bigint, "
                    + $"{job.WorkerId}::int4, '{name}'::varchar, 600::int4)";
        return (ArmOrConsumeJobSleepTimerOutcomeCode)Convert.ToByte(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private async Task<EnqueueJobResponse> EnqueueAsync(CancellationToken ct) =>
        await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3))), ct);

    // A job staged Executing, as a claim leaves it, so the timer writes pass the execution fence.
    private async Task<ExecutionFence> StagedAsync(CancellationToken ct) =>
        await ExecutionFenceStaging.ExecutingAsync(Db, (await EnqueueAsync(ct)).JobId, ct);

    private Task<ArmOrConsumeJobSleepTimerResponse> SleepAsync(ExecutionFence job, string name, int delaySeconds, CancellationToken ct) =>
        Execution.ArmOrConsumeJobSleepTimerAsync(new ArmOrConsumeJobSleepTimerCommand(job, name, delaySeconds, null), ct);

    private async Task<ExecutionFence> StartExecutingAsync(EnqueueJobResponse job, CancellationToken ct)
    {
        const int leaseTtlSeconds = 30;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var worker = await Db.From<WorkerEntity>().Where(w => w.NamespaceId == ns).SingleOrDefaultAsync(ct);
        Assert.NotNull(worker);
        var claimed = Assert.Single(await Execution.ClaimJobAsync(ns, worker!.Id, leaseTtlSeconds, job, ct));
        return new ExecutionFence(claimed.JobId, claimed.ExecutionNumber, worker.Id);
    }

    private async Task MakeDueAsync(long jobId, CancellationToken ct)
    {
        var past = DateTime.UtcNow.AddMinutes(-5);
        var affected = await Db.From<CheckpointEntity>()
            .Where(c => c.JobId == jobId && c.Kind == CheckpointKindCode.Timer && c.CheckpointName == TimerName)
            .UpdateOnlyAsync(() => new CheckpointEntity { DueAtUtc = past }, ct);
        Assert.Equal(1, affected);
    }

    private Task<IReadOnlyList<CheckpointEntity>> TimersAsync(long jobId, CancellationToken ct) =>
        Db.From<CheckpointEntity>().Where(c => c.JobId == jobId && c.Kind == CheckpointKindCode.Timer).ToListAsync(ct);
}
