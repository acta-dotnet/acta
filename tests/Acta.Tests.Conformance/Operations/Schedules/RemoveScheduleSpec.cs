using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Schedules;

/// <summary>
/// Conformance for <c>RemoveSchedule</c>: hard-deletes dynamic schedules and their cursor rows, records
/// <see cref="EventCode.ScheduleRemoved"/>, rejects declared schedules, reports missing targets as NotFound, allows
/// in-flight admitted jobs to finish and settle cleanly, and permits clean re-creation under the same name.
/// </summary>
[ConformanceSpec(
    "schedule.remove",
    "RemoveSchedule hard-deletes dynamic schedules safely",
    Area = "Scheduling",
    Contract = "RemoveSchedule hard-deletes dynamic schedules, emits schedule.removed, rejects declared ones, and lets in-flight jobs settle."
)]
[Deploys("dynamic-report", "dynamic-gate", "recurring-ping")]
public sealed class RemoveScheduleSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<RemoveScheduleSpec>>
{
    private ISchedules Schedules => Jobs.Schedules;

    [Fact(DisplayName = "Hard-deleting a dynamic schedule removes its rows, audits schedule.removed, and allows clean re-creation")]
    public async Task Remove_hard_deletes_audits_and_allows_recreation()
    {
        var ct = TestContext.Current.CancellationToken;
        var scheduleName = Unique("to-remove");
        var lookup = new ScheduleLookup(TestNamespace, "dynamic-report", scheduleName);

        var created = await Schedules.UpsertAsync(scheduleName, new DynamicReportInput("ap-south"), "*/5 * * * *", ct: ct);
        Assert.Equal(ControlAction.Applied, created.Action);
        var before = await Schedules.GetAsync(lookup, ct);
        Assert.NotNull(before);

        var removed = await Jobs.As("admin-op").Schedules.RemoveAsync(lookup, reasonMessage: "retired customer", ct: ct);
        Assert.Equal(ControlAction.Applied, removed.Action);

        Assert.Null(await Schedules.GetAsync(lookup, ct));
        Assert.Empty(await Db.From<ScheduleEntity>().Where(s => s.Id == before.ScheduleId).ToListAsync(ct));
        Assert.Empty(await Db.From<ScheduleStateEntity>().Where(s => s.Id == before.ScheduleId).ToListAsync(ct));

        var ev = Assert.Single(
            await Db.From<EventEntity>()
                .Where(e => e.DefinitionId == before.DefinitionId && e.EventCode == EventCode.ScheduleRemoved)
                .ToListAsync(ct)
        );
        Assert.Equal("admin-op", ev.Actor);
        Assert.Equal("retired customer", ev.EventMessage);
        Assert.Equal(scheduleName, EventDetail(ev, "schedule"));

        // Removing again returns NotFound.
        Assert.Equal(ControlAction.NotFound, (await Schedules.RemoveAsync(lookup, ct: ct)).Action);

        // Re-creating a dynamic schedule with the same name succeeds cleanly.
        var recreated = await Schedules.UpsertAsync(scheduleName, new DynamicReportInput("ap-north"), "*/10 * * * *", ct: ct);
        Assert.Equal(ControlAction.Applied, recreated.Action);
        Assert.True(recreated.Created);
        Assert.Equal(0, recreated.Version);
    }

    [Fact(DisplayName = "Removing a declared schedule is rejected and removing an absent path reports NotFound")]
    public async Task Remove_rejects_declared_and_reports_missing_as_not_found()
    {
        var ct = TestContext.Current.CancellationToken;

        var declaredLookup = new ScheduleLookup(TestNamespace, "recurring-ping", "every-5-minutes");
        var rejected = await Schedules.RemoveAsync(declaredLookup, reasonMessage: "try delete", ct: ct);
        Assert.Equal(ControlAction.Rejected, rejected.Action);
        Assert.NotNull(await Schedules.GetAsync(declaredLookup, ct));

        Assert.Equal(
            ControlAction.NotFound,
            (await Schedules.RemoveAsync(new ScheduleLookup(TestNamespace, "dynamic-report", "no-such"), ct: ct)).Action
        );
        Assert.Equal(
            ControlAction.NotFound,
            (await Schedules.RemoveAsync(new ScheduleLookup(TestNamespace, "no-such-job", "s1"), ct: ct)).Action
        );
        Assert.Equal(
            ControlAction.NotFound,
            (await Schedules.RemoveAsync(new ScheduleLookup(Unique("no-such-ns"), "dynamic-report", "s1"), ct: ct)).Action
        );
    }

    [Fact(DisplayName = "An in-flight job admitted from a removed dynamic schedule finishes and settles cleanly")]
    public async Task In_flight_job_settles_cleanly_after_schedule_hard_delete()
    {
        var ct = TestContext.Current.CancellationToken;
        var gateKey = Unique("gate");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DynamicScheduleProbes.Gates[gateKey] = (entered, release);
        try
        {
            var scheduleName = Unique("inflight-rm");
            var tenant = Unique("gate-tenant");
            await Jobs.Tenants.RegisterAsync(tenant, ct: ct);
            var upserted = await Schedules.UpsertAsync(
                scheduleName,
                new DynamicGateInput(gateKey),
                "0 0 1 1 *",
                o => o.TenantName = tenant,
                ct
            );
            Assert.Equal(ControlAction.Applied, upserted.Action);

            var lookup = new ScheduleLookup(TestNamespace, "dynamic-gate", scheduleName);
            var triggered = await Schedules.TriggerAsync(lookup, ct: ct);
            Assert.Equal(ControlAction.Applied, triggered.Action);
            Assert.NotNull(triggered.JobRef);

            var runTask = Runtime.RunOnceAsync(TestNamespace, ct);

            // Wait until the worker is actively executing the admitted job.
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);

            // Hard-delete the schedule while its admitted job is Executing.
            var removed = await Schedules.RemoveAsync<DynamicGateInput>(scheduleName, "removed mid-flight", ct);
            Assert.Equal(ControlAction.Applied, removed.Action);
            Assert.Null(await Schedules.GetAsync(lookup, ct));

            // Release the handler and prove the job settles Succeeded with zero errors.
            release.TrySetResult();
            Assert.Equal(RunOnceStatus.Succeeded, await runTask);
            var outcome = await Jobs.WaitAsync<DynamicGateOutcome>(JobLookup.ByRef(triggered.JobRef.Value), TimeSpan.FromSeconds(15), ct);
            var result = outcome.ValueOrThrow();
            Assert.Equal(gateKey, result.GateKey);
            Assert.Equal(tenant, result.Tenant);
        }
        finally
        {
            release.TrySetResult();
            DynamicScheduleProbes.Gates.TryRemove(gateKey, out _);
        }
    }
}
