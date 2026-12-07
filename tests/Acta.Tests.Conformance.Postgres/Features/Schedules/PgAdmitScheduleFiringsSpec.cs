using Acta.Tests.Conformance.Postgres.Testing;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Postgres.Features.Schedules;

/// <summary>
/// Two edges of the PostgreSQL apply of an admission plan. The state lock joins each schedule's declaration, so a state
/// row whose <c>schedules</c> row is gone is not locked, while the member fence still rejects its group so a hard-deleted
/// dynamic schedule cannot ghost-fire its slot. A slot's validity is joined to the groups by the slot's id, so every
/// group naming the slot shares it.
/// </summary>
[Deploys("recurring-ping")]
public sealed class PgAdmitScheduleFiringsSpec : ActaRuntimeTestBase<PgConformanceFixture, JobsOf<PgAdmitScheduleFiringsSpec>>
{
    [Fact(DisplayName = "A member whose schedules row is gone waits for no lock on its state row and fences out its group")]
    public async Task A_member_without_its_declaration_is_unlocked_and_fences_its_group()
    {
        var ct = TestContext.Current.CancellationToken;
        var (slotId, slotVersion, schedule) = await ReadSlotAsync(ct);
        var scheduleId = schedule.Config.Id;
        Assert.Equal(1, await Db.From<ScheduleEntity>().Where(s => s.Id == scheduleId).DeleteAsync(ct));
        Assert.Equal(
            1,
            await Db.From<ScheduleStateEntity>()
                .Where(s => s.Id == scheduleId)
                .UpdateOnlyAsync(() => new ScheduleStateEntity { Version = schedule.Cursor.Version + 1 }, ct)
        );

        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var holder = await RowLockGate.HoldAsync(Db, connection, "schedules_state", "schedule_id", scheduleId, ct);

        var read = AdmitScheduleFiringsValues.Check(0, scheduleId, schedule.ScheduleName, schedule.Cursor.Version, schedule.Version);
        var admitted = await AdmitAsync([Fire(0, slotId, slotVersion)], [read], ct).WaitAsync(SpecWaits.Gate, ct);

        Assert.False(Assert.Single(admitted.Groups).Applied);
        Assert.Equal(JobStatusCode.Idle, (await ReadJobAsync(slotId, ct)).Status);
    }

    [Fact(
        DisplayName = "Of two groups naming one slot, one planned at a version the slot never had applies beside one planned at the slot's own"
    )]
    public async Task Two_groups_naming_one_slot_share_its_validity()
    {
        var ct = TestContext.Current.CancellationToken;
        var (slotId, slotVersion, _) = await ReadSlotAsync(ct);
        var stale = new AdmitScheduleFiringsGroup(1, slotId, slotVersion + 1, null, null, Admit: false, Envelope: null);

        var admitted = await AdmitAsync([Fire(0, slotId, slotVersion), stale], [], ct);

        Assert.Equal([(0, true), (1, true)], admitted.Groups.Select(g => (g.Ordinal, g.Applied)).OrderBy(g => g.Ordinal));
        Assert.Equal(JobStatusCode.Ready, (await ReadJobAsync(slotId, ct)).Status);
    }

    private async Task<(long SlotId, long SlotVersion, ScheduleRow Schedule)> ReadSlotAsync(CancellationToken ct)
    {
        var slotId = await ScheduleTestOps.SlotIdAsync(Db, TestNamespace, "recurring-ping", ct);
        var slot = await ReadJobAsync(slotId, ct);
        Assert.Equal(JobStatusCode.Idle, slot.Status);
        return (slotId, slot.Version, Assert.Single(await ScheduleTestOps.ReadAsync(Db, slotId, ct)));
    }

    private static AdmitScheduleFiringsGroup Fire(int ordinal, long slotId, long slotVersion) =>
        new(
            ordinal,
            slotId,
            slotVersion,
            null,
            null,
            Admit: true,
            Envelope: new FiringEnvelope(Guid.CreateVersion7(), FiringEnvelope.ManualKind, DateTime.UtcNow, []).ToJson()
        );

    private Task<AdmitScheduleFiringsResponse> AdmitAsync(
        IReadOnlyList<AdmitScheduleFiringsGroup> groups,
        IReadOnlyList<AdmitScheduleFiringsValues> rows,
        CancellationToken ct
    ) =>
        Services
            .GetRequiredService<AdmitScheduleFiringsHandler>()
            .HandleAsync(new AdmitScheduleFiringsCommand(Runtime.RegisteredNamespaceIds[TestNamespace], groups, rows), ct);
}
