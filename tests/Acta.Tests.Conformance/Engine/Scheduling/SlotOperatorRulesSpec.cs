using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Engine.Scheduling;

/// <summary>
/// The job verbs' slot rule: a restart is refused while a firing is outstanding and otherwise returns the slot to Idle.
/// </summary>
[ConformanceSpec(
    "job.slot-operator-rules",
    "A slot restarts only with no firing outstanding",
    Area = "Scheduling",
    Contract = "RestartAsync rejects a slot with a firing outstanding, and a restart with none returns the slot to Idle."
)]
public sealed class SlotOperatorRulesSpec : ActaRuntimeTestBase<ConformanceFixture, RescheduleSlotManifest>
{
    // Live schedule cursors are this spec's subject; the harness default would park them.
    protected override bool ParkScheduleSlots => false;

    protected override void ConfigureServices(IServiceCollection services, string testNamespace)
    {
        services.AddSingleton<IActaClock>(FakeClock.AtRealMinute());
        base.ConfigureServices(services, testNamespace);
    }

    [Fact(DisplayName = "A restart of a slot with a firing outstanding is rejected, and one with none returns the slot to Idle")]
    public async Task A_slot_restarts_only_with_no_firing_outstanding()
    {
        var ct = TestContext.Current.CancellationToken;
        var slotId = await ScheduleTestOps.SlotIdAsync(Db, TestNamespace, RescheduleSlotManifest.JobName, ct);
        Assert.Equal(ControlAction.Applied, (await Jobs.RescheduleAsync(JobLookup.ById(slotId), ct: ct)).Action);

        Assert.Equal(ControlAction.Rejected, (await Jobs.RestartAsync(JobLookup.ById(slotId), ct: ct)).Action);

        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(slotId, ct));
        var restarted = await Jobs.RestartAsync(JobLookup.ById(slotId), ct: ct);
        Assert.Equal((ControlAction.Applied, JobStatusCode.Idle), (restarted.Action, restarted.Status));
        Assert.Equal(JobStatusCode.Idle, (await ReadJobAsync(slotId, ct)).Status);
    }
}
