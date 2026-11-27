using Acta.Tests.Conformance.Postgres.Testing;
using Acta.Tests.Conformance.Testing;
using Xunit;

namespace Acta.Tests.Conformance.Postgres.Features.Schedules;

/// <summary>
/// <c>TriggerSchedule</c> reads the slot's firing in the statement that locks the slot's state row. After a wait
/// PostgreSQL fetches only the locked row again, so a trigger that waited there on a completion settling the slot reads
/// the slot Idle and its firing as it was before the wait.
/// </summary>
[Deploys("recurring-ping")]
public sealed class PgTriggerScheduleSpec : ActaRuntimeTestBase<PgConformanceFixture, JobsOf<PgTriggerScheduleSpec>>
{
    [Fact(DisplayName = "A trigger that waited on the completion settling its slot reads the firing still Pending and is rejected")]
    public async Task A_trigger_behind_the_slot_completion_reads_the_firing_from_before_its_wait()
    {
        Assert.SkipWhen(
            IntegrationConfig.PostgresServer != PgServer.PostgreSql,
            "The answer pinned is PostgreSQL's; on YugabyteDB the same race answers Applied."
        );
        var ct = TestContext.Current.CancellationToken;
        var slotId = await ScheduleTestOps.SlotIdAsync(Db, TestNamespace, "recurring-ping", ct);
        var lookup = new ScheduleLookup(TestNamespace, "recurring-ping", "every-5-minutes");
        Assert.Equal(ControlAction.Applied, (await Operations.Schedules.TriggerAsync(lookup, ct: ct)).Action);

        // The slot's completion, written and not yet committed: the slot Idle again and its firing settled.
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var completion = await connection.BeginTransactionAsync(ct);
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = completion;
            cmd.CommandText =
                $"UPDATE {Db.Qualify("jobs_state")} SET job_status_code = 40 /* JobStatusCode.Idle */, next_run_at_utc = NULL, "
                + $"version = version + 1 WHERE job_id = {slotId}; "
                + $"UPDATE {Db.Qualify("checkpoints")} SET checkpoint_status_code = 100 /* CheckpointStatusCode.Succeeded */ "
                + $"WHERE job_id = {slotId} AND checkpoint_kind_code = 60 /* CheckpointKindCode.Firing */";
            Assert.Equal(2, await cmd.ExecuteNonQueryAsync(ct));
        }

        var raced = Operations.Schedules.TriggerAsync(lookup, ct: ct);
        await LockWaitProbe.WaitAsync(Db, "_trigger_schedule_slot", LockWait.Row, raced, completion, ct);
        await completion.CommitAsync(ct);

        Assert.Equal(ControlAction.Rejected, (await raced).Action);
        Assert.Equal(JobStatusCode.Idle, (await ReadJobAsync(slotId, ct)).Status);
        Assert.Equal(ControlAction.Applied, (await Operations.Schedules.TriggerAsync(lookup, ct: ct)).Action);
    }
}
