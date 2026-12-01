using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Xunit;

namespace Acta.Tests.Conformance.Engine.Scheduling;

/// <summary>
/// A slot verb that waited on the slot's state row decides on the firing as the row's holder committed it: a firing the
/// holder settled while the verb waited reads settled, so a trigger fires the slot, a resume returns it Idle, a
/// reschedule writes its manual firing, and a restart applies.
/// </summary>
[ConformanceSpec(
    "job.slot-firing-race",
    "A verb that waited on a slot reads the firing its holder committed",
    Area = "Scheduling",
    Contract = "Trigger, resume, reschedule and restart of a slot decide on its firing as committed by the transaction they waited on."
)]
public sealed class SlotFiringRaceSpec : ActaRuntimeTestBase<ConformanceFixture, RescheduleSlotManifest>
{
    // Each fact holds the slot's state and checkpoint rows until a verb waits on them, which would stall any spec that scans those tables.
    protected override bool OwnSchema => true;

    [Fact(DisplayName = "A trigger that waited on the completion settling its slot reads the firing settled and fires the slot")]
    public async Task A_trigger_behind_the_slot_completion_fires_the_slot()
    {
        var ct = TestContext.Current.CancellationToken;
        var slotId = await FiringSlotAsync(ct);
        var lookup = new ScheduleLookup(TestNamespace, RescheduleSlotManifest.JobName, RescheduleSlotManifest.ScheduleName);

        var triggered = await BehindSettlementAsync(
            slotId,
            JobStatusCode.Idle,
            CheckpointStatusCode.Succeeded,
            "trigger_schedule",
            () => Jobs.Schedules.TriggerAsync(lookup, ct: ct),
            ct
        );

        Assert.Equal(ControlAction.Applied, triggered.Action);
        Assert.Equal(JobStatusCode.Ready, (await ReadJobAsync(slotId, ct)).Status);
        Assert.Equal(CheckpointStatusCode.Pending, await FiringStatusAsync(slotId, ct));
    }

    [Fact(
        DisplayName = "A resume that waited on a paused slot's row reads the firing the row's holder cancelled and resumes the slot Idle"
    )]
    public async Task A_resume_behind_a_cancelled_firing_resumes_the_slot_idle()
    {
        var ct = TestContext.Current.CancellationToken;
        var slotId = await FiringSlotAsync(ct);
        Assert.Equal(ControlAction.Applied, (await Jobs.PauseAsync(JobLookup.ById(slotId), ct: ct)).Action);

        // As a retire of the slot's definition does: the firing cancelled, the slot left Paused.
        var resumed = await BehindSettlementAsync(
            slotId,
            JobStatusCode.Paused,
            CheckpointStatusCode.Cancelled,
            "resume_job",
            () => Jobs.ResumeAsync(JobLookup.ById(slotId), ct: ct),
            ct
        );

        Assert.Equal((ControlAction.Applied, JobStatusCode.Idle), (resumed.Action, resumed.Status));
        Assert.Equal(JobStatusCode.Idle, (await ReadJobAsync(slotId, ct)).Status);
    }

    [Fact(DisplayName = "A reschedule that waited on the completion settling its slot reads the firing settled and writes a manual firing")]
    public async Task A_reschedule_behind_the_slot_completion_writes_a_manual_firing()
    {
        var ct = TestContext.Current.CancellationToken;
        var slotId = await FiringSlotAsync(ct);

        var rescheduled = await BehindSettlementAsync(
            slotId,
            JobStatusCode.Idle,
            CheckpointStatusCode.Succeeded,
            "reschedule_job",
            () => Jobs.RescheduleAsync(JobLookup.ById(slotId), ct: ct),
            ct
        );

        Assert.Equal((ControlAction.Applied, JobStatusCode.Ready), (rescheduled.Action, rescheduled.Status));
        Assert.Equal(CheckpointStatusCode.Pending, await FiringStatusAsync(slotId, ct));
    }

    [Fact(DisplayName = "A restart that waited on the completion settling its slot reads the firing settled and restarts the slot Idle")]
    public async Task A_restart_behind_the_slot_completion_restarts_the_slot_idle()
    {
        var ct = TestContext.Current.CancellationToken;
        var slotId = await FiringSlotAsync(ct);

        var restarted = await BehindSettlementAsync(
            slotId,
            JobStatusCode.Idle,
            CheckpointStatusCode.Succeeded,
            "restart_job",
            () => Jobs.RestartAsync(JobLookup.ById(slotId), ct: ct),
            ct
        );

        Assert.Equal((ControlAction.Applied, JobStatusCode.Idle), (restarted.Action, restarted.Status));
        Assert.Equal(JobStatusCode.Idle, (await ReadJobAsync(slotId, ct)).Status);
    }

    /// <summary>The slot mid-firing: Ready, with the manual firing a reschedule to now admits Pending.</summary>
    private async Task<long> FiringSlotAsync(CancellationToken ct)
    {
        Assert.SkipWhen(
            Db.Provider == DbProvider.Sqlite,
            "SQLite runs one writer at a time, so no transaction holds the slot's row while a verb waits on it."
        );
        var slotId = await ScheduleTestOps.SlotIdAsync(Db, TestNamespace, RescheduleSlotManifest.JobName, ct);
        Assert.Equal(ControlAction.Applied, (await Jobs.RescheduleAsync(JobLookup.ById(slotId), ct: ct)).Action);
        return slotId;
    }

    /// <summary>
    /// Runs <paramref name="act"/> behind a transaction that holds the slot's state row, leaves the slot
    /// <paramref name="slot"/> and settles its firing as <paramref name="firing"/>, and commits it once the act waits on
    /// the row in the batch whose stem, in snake case, <paramref name="batch"/> names.
    /// </summary>
    private async Task<T> BehindSettlementAsync<T>(
        long slotId,
        JobStatusCode slot,
        CheckpointStatusCode firing,
        string batch,
        Func<Task<T>> act,
        CancellationToken ct
    )
    {
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var holder = await connection.BeginTransactionAsync(ct);
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = holder;
            cmd.CommandText =
                $"UPDATE {Db.Qualify("jobs_state")} SET job_status_code = {(int)slot}, "
                + $"next_run_at_utc = {(slot == JobStatusCode.Idle ? "NULL" : "next_run_at_utc")}, version = version + 1 WHERE job_id = {slotId}; "
                + $"UPDATE {Db.Qualify("checkpoints")} SET checkpoint_status_code = {(int)firing} "
                + $"WHERE job_id = {slotId} AND checkpoint_kind_code = 60 /* CheckpointKindCode.Firing */";
            Assert.Equal(2, await cmd.ExecuteNonQueryAsync(ct));
        }

        var acting = act();
        // SQL Server's probe reads the whole batch's text, PostgreSQL's the waiting statement's, which names its lock.
        var waiting = Db.Provider == DbProvider.SqlServer ? "@p_job_id" : batch + "_lock";
        await LockWaitProbe.WaitAsync(Db, waiting, LockWait.Row, acting, holder, ct);
        await holder.CommitAsync(ct);
        return await acting.WaitAsync(SpecWaits.Gate, ct);
    }

    private async Task<CheckpointStatusCode?> FiringStatusAsync(long slotId, CancellationToken ct) =>
        Assert
            .Single(await Db.From<CheckpointEntity>().Where(c => c.JobId == slotId && c.Kind == CheckpointKindCode.Firing).ToListAsync(ct))
            .Status;
}
