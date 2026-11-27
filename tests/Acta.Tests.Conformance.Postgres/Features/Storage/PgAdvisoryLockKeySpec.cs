using Acta.Tests.Conformance.Postgres.Testing;
using Acta.Tests.Conformance.Testing;
using Xunit;

namespace Acta.Tests.Conformance.Postgres.Features.Storage;

/// <summary>
/// On a schema installed under a name of its own, the schedule lock a statement batch takes and the one
/// <c>complete_executions</c> takes are the lock <see cref="AdvisoryLockKey"/> numbers for that name, so a session holding
/// it holds up both. The statement catalog renders the batch for the schema, and the routine takes the key from its caller.
/// </summary>
[Deploys("recurring-ping")]
public sealed class PgAdvisoryLockKeySpec : ActaRuntimeTestBase<PgConformanceFixture, JobsOf<PgAdvisoryLockKeySpec>>
{
    protected override bool OwnSchema => true;

    [Fact(DisplayName = "On a schema of its own, a trigger and the slot's completion wait for the schedule lock its key names")]
    public async Task The_schedule_lock_excludes_on_a_schema_of_its_own()
    {
        var ct = TestContext.Current.CancellationToken;
        var slotId = await ScheduleTestOps.SlotIdAsync(Db, TestNamespace, "recurring-ping", ct);
        var lookup = new ScheduleLookup(TestNamespace, "recurring-ping", "every-5-minutes");

        var triggered = await UnderScheduleLockAsync("_trigger_schedule_lock", () => Operations.Schedules.TriggerAsync(lookup, ct: ct), ct);
        Assert.Equal(ControlAction.Applied, triggered.Action);

        var completed = await UnderScheduleLockAsync("complete_executions", () => Runtime.RunOnceAsync(slotId, ct), ct);
        Assert.Equal(RunOnceStatus.Completed, completed);
    }

    // Holds the namespace's schedule lock exclusive until the act waits for it, then lets the act through.
    private async Task<T> UnderScheduleLockAsync<T>(string sqlFragment, Func<Task<T>> act, CancellationToken ct)
    {
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var holder = await connection.BeginTransactionAsync(ct);
        await ScheduleLockGate.HoldAsync(Db, connection, holder, Runtime.RegisteredNamespaceIds[TestNamespace], exclusive: true, ct);

        var acting = act();
        await LockWaitProbe.WaitAsync(Db, sqlFragment, LockWait.ApplicationLock, acting, holder, ct);
        await holder.RollbackAsync(ct);
        return await acting;
    }
}
