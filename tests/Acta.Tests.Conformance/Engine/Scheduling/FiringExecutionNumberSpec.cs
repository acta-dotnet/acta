using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Engine.Scheduling;

/// <summary>
/// Conformance for the execution number on a slot's firing envelope: the slot's own completion settles the envelope under
/// the execution that completed, and a reschedule, a trigger, or a cancel writes the envelope with no execution, over one
/// an execution settled.
/// </summary>
[ConformanceSpec(
    "schedule.firing-execution-number",
    "A firing envelope names the execution that settled it, or none",
    Area = "Scheduling",
    Contract = "A slot's completion settles its firing under the completing execution, and a reschedule, a trigger or a cancel writes the envelope with no execution."
)]
public sealed class FiringExecutionNumberSpec : ActaRuntimeTestBase<ConformanceFixture, RescheduleSlotManifest>
{
    // Live schedule cursors are this spec's subject; the harness default would park them.
    protected override bool ParkScheduleSlots => false;

    protected override void ConfigureServices(IServiceCollection services, string testNamespace)
    {
        services.AddSingleton<IActaClock>(FakeClock.AtRealMinute());
        base.ConfigureServices(services, testNamespace);
    }

    [Fact(
        DisplayName = "A slot's firing is settled under the execution that completed it, and written with none by a reschedule, a trigger and a cancel"
    )]
    public async Task Firing_envelope_names_only_the_settling_execution()
    {
        var ct = TestContext.Current.CancellationToken;
        var slotId = await ScheduleTestOps.SlotIdAsync(Db, TestNamespace, RescheduleSlotManifest.JobName, ct);

        Assert.Equal(ControlAction.Applied, (await Jobs.RescheduleAsync(JobLookup.ById(slotId), reasonMessage: "run now", ct: ct)).Action);
        Assert.Equal((CheckpointStatusCode.Pending, (long?)null), await FiringAsync(slotId, ct));
        await RunAndAssertSettledAsync(slotId, ct);

        var lookup = new ScheduleLookup(TestNamespace, RescheduleSlotManifest.JobName, RescheduleSlotManifest.ScheduleName);
        Assert.Equal(ControlAction.Applied, (await Operations.Schedules.TriggerAsync(lookup, ct: ct)).Action);
        Assert.Equal((CheckpointStatusCode.Pending, (long?)null), await FiringAsync(slotId, ct));
        await RunAndAssertSettledAsync(slotId, ct);

        Assert.Equal(ControlAction.Applied, (await Jobs.RescheduleAsync(JobLookup.ById(slotId), reasonMessage: "again", ct: ct)).Action);
        Assert.Equal((CheckpointStatusCode.Pending, (long?)null), await FiringAsync(slotId, ct));

        await CheckpointExecutionStaging.CreditAsync(Db, slotId, CheckpointKindCode.Firing, ct);
        Assert.Equal(ControlAction.Applied, (await Jobs.CancelAsync(JobLookup.ById(slotId), ct: ct)).Action);
        Assert.Equal((CheckpointStatusCode.Cancelled, (long?)null), await FiringAsync(slotId, ct));
    }

    private async Task RunAndAssertSettledAsync(long slotId, CancellationToken ct)
    {
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(slotId, ct));
        var execution = (await ReadJobAsync(slotId, ct)).ExecutionNumber;
        Assert.Equal((CheckpointStatusCode.Succeeded, (long?)execution), await FiringAsync(slotId, ct));
    }

    private async Task<(CheckpointStatusCode? Status, long? ExecutionNumber)> FiringAsync(long slotId, CancellationToken ct)
    {
        var firing = await Db.From<CheckpointEntity>()
            .Where(c => c.JobId == slotId && c.Kind == CheckpointKindCode.Firing)
            .SingleOrDefaultAsync(ct);
        Assert.NotNull(firing);
        return (firing.Status, firing.ExecutionNumber);
    }
}
