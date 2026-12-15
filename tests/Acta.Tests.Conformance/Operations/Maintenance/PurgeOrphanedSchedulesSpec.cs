using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Maintenance;

/// <summary>
/// Conformance for <c>sys.retention</c>'s schedule delete (<c>PurgeOrphanedSchedules</c>): removes expired orphaned
/// schedules and retired per-occurrence schedules with zero outstanding roots in bounded batches, while keeping active,
/// recent, outstanding, retired-slot, and other-namespace schedules intact.
/// </summary>
[ConformanceSpec(
    "purge-orphaned-schedules.batches",
    "Purge deletes expired orphaned and retired per-occurrence schedules",
    Area = "Schedules",
    Contract = "A batch deletes expired orphaned or retired per-occurrence schedules with zero outstanding roots, leaving live, recent, in-flight, and other-namespace rows."
)]
[Deploys("add-numbers")]
public sealed class PurgeOrphanedSchedulesSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<PurgeOrphanedSchedulesSpec>>
{
    [Fact(DisplayName = "Batches purge expired orphaned and retired per-occurrence schedules and keep guarded rows intact")]
    public async Task Batches_purge_eligible_schedules_and_keep_guarded_rows()
    {
        var ct = TestContext.Current.CancellationToken;
        var seeder = new ActaTestSeeder(Db);
        var ns = await seeder.SeedJobNamespaceAsync(Unique("sched-ns") + "-" + Guid.NewGuid().ToString("N")[..8], ct: ct);
        var otherNs = await seeder.SeedJobNamespaceAsync(Unique("sched-other") + "-" + Guid.NewGuid().ToString("N")[..8], ct: ct);

        var activeDef = await SeedDefinitionAsync(ns, Unique("active-def"), DefinitionStatus.Active, ct);
        var retiredDef = await SeedDefinitionAsync(ns, Unique("retired-def"), DefinitionStatus.Retired, ct);
        var otherDef = await SeedDefinitionAsync(otherNs, Unique("other-def"), DefinitionStatus.Retired, ct);
        var slotJobId = await SeedSlotJobAsync(ns, retiredDef, ct);
        var orphanedSlotJobId = await SeedSlotJobAsync(ns, activeDef, ct);

        var cutoff = DateTime.UtcNow;
        var oldStamp = cutoff.AddDays(-5);
        var recentStamp = cutoff.AddMinutes(5);

        // Four eligible schedules in ns (2 orphaned declared + 1 retired declared + 1 retired dynamic with tenant) to
        // test batching (batchSize = 2 -> 2, 2, 0) and ScheduleRemoved audit emission.
        var tenantName = Unique("purge-tenant");
        var tenantId = (await Services.GetRequiredService<IJobs>().Tenants.RegisterAsync(tenantName, ct: ct)).TenantId;
        var orphan1 = await SeedScheduleAsync(ns, activeDef, null, "orphan-1", ScheduleStatus.Orphaned, 0, oldStamp, ct);
        var orphan2 = await SeedScheduleAsync(ns, activeDef, null, "orphan-2", ScheduleStatus.Orphaned, 0, oldStamp, ct);
        var retiredPerOcc = await SeedScheduleAsync(ns, retiredDef, null, "retired-per-occ", ScheduleStatus.Active, 0, oldStamp, ct);
        var retiredDynamic = await SeedScheduleAsync(
            ns,
            retiredDef,
            null,
            "retired-dynamic",
            ScheduleStatus.Active,
            0,
            oldStamp,
            ct,
            origin: ScheduleOrigin.Dynamic,
            tenantId: tenantId
        );

        // Six guarded schedules that must survive (including both retired and orphaned slot schedules owned by jobs).
        var activeLive = await SeedScheduleAsync(ns, activeDef, null, "active-live", ScheduleStatus.Active, 0, oldStamp, ct);
        var recentOrphan = await SeedScheduleAsync(ns, activeDef, null, "recent-orphan", ScheduleStatus.Orphaned, 0, recentStamp, ct);
        var inFlightOrphan = await SeedScheduleAsync(ns, activeDef, null, "inflight-orphan", ScheduleStatus.Orphaned, 1, oldStamp, ct);
        var retiredSlot = await SeedScheduleAsync(ns, retiredDef, slotJobId, "retired-slot", ScheduleStatus.Active, 0, oldStamp, ct);
        var orphanedSlot = await SeedScheduleAsync(
            ns,
            activeDef,
            orphanedSlotJobId,
            "orphaned-slot",
            ScheduleStatus.Orphaned,
            0,
            oldStamp,
            ct
        );
        var otherNsOrphan = await SeedScheduleAsync(otherNs, otherDef, null, "other-orphan", ScheduleStatus.Orphaned, 0, oldStamp, ct);

        var maintenance = Services.GetRequiredService<MaintenanceOperations>();
        List<int> purged = [];
        for (var i = 0; i < 3; i++)
        {
            purged.Add(
                (await maintenance.PurgeOrphanedSchedulesAsync(new PurgeOrphanedSchedulesCommand(ns, cutoff, BatchSize: 2), ct)).Purged
            );
        }

        Assert.Equal([2, 2, 0], purged);

        var remainingSchedules = (await Db.From<ScheduleEntity>().Where(s => s.NamespaceId == ns).ToListAsync(ct))
            .Select(s => s.Id)
            .Order()
            .ToArray();
        var remainingStates = (await Db.From<ScheduleStateEntity>().Where(s => s.NamespaceId == ns).ToListAsync(ct))
            .Select(s => s.Id)
            .Order()
            .ToArray();
        var expectedSurvivors = new[] { activeLive, recentOrphan, inFlightOrphan, retiredSlot, orphanedSlot }.Order().ToArray();

        Assert.Equal(expectedSurvivors, remainingSchedules);
        Assert.Equal(expectedSurvivors, remainingStates);
        Assert.DoesNotContain(orphan1, remainingSchedules);
        Assert.DoesNotContain(orphan2, remainingSchedules);
        Assert.DoesNotContain(retiredPerOcc, remainingSchedules);
        Assert.DoesNotContain(retiredDynamic, remainingSchedules);
        Assert.Single(await Db.From<ScheduleEntity>().Where(s => s.NamespaceId == otherNs && s.Id == otherNsOrphan).ToListAsync(ct));

        // Every purged schedule records EventCode.ScheduleRemoved on its definition with its name and tenant_id.
        var removedEvents = await Db.From<EventEntity>()
            .Where(e => e.NamespaceId == ns && e.EventCode == EventCode.ScheduleRemoved)
            .ToListAsync(ct);
        Assert.Equal(4, removedEvents.Count);
        Assert.Equal(
            ["orphan-1", "orphan-2", "retired-dynamic", "retired-per-occ"],
            removedEvents.Select(e => EventDetail(e, "schedule")!).Order().ToArray()
        );
        var dynEvent = Assert.Single(removedEvents, e => EventDetail(e, "schedule") == "retired-dynamic");
        Assert.Equal(EntityKind.Definition, dynEvent.EntityCode);
        Assert.Equal(retiredDef, dynEvent.EntityId);
        Assert.Equal(retiredDef, dynEvent.DefinitionId);
        Assert.Equal(tenantId, dynEvent.TenantId);
    }

    private Task<int> SeedDefinitionAsync(int ns, string name, DefinitionStatus status, CancellationToken ct) =>
        Db.From<DefinitionEntity>()
            .InsertAsync<int>(
                new DefinitionEntity
                {
                    NamespaceId = ns,
                    DefinitionName = name,
                    Priority = JobPriority.Normal,
                    MaxAttempts = 1,
                    Backoff = "none",
                    ExecutionTimeoutSeconds = 60,
                    DeadlineSeconds = 0,
                    DeadlineBehavior = DeadlineBehavior.Strict,
                    JobRetentionSeconds = 60,
                    InputTypeName = "none",
                    InputFormatId = JobPayloadFormat.None.Id,
                    InputFormatName = JobPayloadFormat.None.Name,
                    ResultFormatId = JobPayloadFormat.None.Id,
                    ResultFormatName = JobPayloadFormat.None.Name,
                    EventRecording = EventRecording.Failures,
                    AlertProfile = AlertProfile.None,
                    FiringFailurePolicy = FiringFailurePolicy.Continue,
                    ScheduledDelivery = ScheduledDelivery.PerOccurrence,
                    DefaultInputFormatId = JobPayloadFormat.None.Id,
                    TenantRequirement = TenantRequirement.Optional,
                    DefinitionHash = "hash",
                    CreatedDeploymentVersion = "test",
                    Manifest = DurableNameManifest.AllUnknown,
                    Status = status,
                },
                ct
            );

    private async Task<long> SeedSlotJobAsync(int ns, int definitionId, CancellationToken ct)
    {
        var jobId = await Db.From<JobEntity>()
            .InsertAsync<long>(
                new JobEntity
                {
                    Kind = JobKind.Permanent,
                    JobRef = Guid.NewGuid(),
                    NamespaceId = ns,
                    DefinitionId = definitionId,
                    InputFormatId = JobPayloadFormat.None.Id,
                    EventRecording = EventRecording.Failures,
                },
                ct
            );
        await Db.From<JobStateEntity>()
            .InsertAsync<long>(
                new JobStateEntity
                {
                    Id = jobId,
                    NamespaceId = ns,
                    Status = JobStatus.Idle,
                    Priority = JobPriority.Normal,
                },
                ct
            );
        return jobId;
    }

    private async Task<int> SeedScheduleAsync(
        int ns,
        int definitionId,
        long? jobId,
        string name,
        ScheduleStatus status,
        int outstanding,
        DateTime modifiedAtUtc,
        CancellationToken ct,
        ScheduleOrigin origin = ScheduleOrigin.Declared,
        int? tenantId = null
    )
    {
        var scheduleId = await Db.From<ScheduleEntity>()
            .InsertAsync<int>(
                new ScheduleEntity
                {
                    NamespaceId = ns,
                    DefinitionId = definitionId,
                    JobId = jobId,
                    ScheduleName = name,
                    Origin = origin,
                    TenantId = tenantId,
                    Expression = "0 * * * *",
                    TimeZoneId = "UTC",
                    ExpressionKind = ScheduleExpressionKind.Cron,
                    MisfireStrategy = MisfireStrategy.Skip,
                    TimingFingerprint = "fp",
                    MaxOutstanding = 1,
                    FullBehavior = ScheduleFullBehavior.Wait,
                    Status = status,
                },
                ct
            );
        await Db.From<ScheduleStateEntity>()
            .InsertAsync<int>(
                new ScheduleStateEntity
                {
                    Id = scheduleId,
                    NamespaceId = ns,
                    EvaluationStatus = ScheduleEvaluationStatus.Exhausted,
                    OutstandingCount = outstanding,
                },
                ct
            );
        await Db.From<ScheduleEntity>()
            .Where(s => s.Id == scheduleId)
            .UpdateOnlyAsync(() => new ScheduleEntity { ModifiedAtUtc = modifiedAtUtc }, ct);
        await Db.From<ScheduleStateEntity>()
            .Where(s => s.Id == scheduleId)
            .UpdateOnlyAsync(() => new ScheduleStateEntity { ModifiedAtUtc = modifiedAtUtc, OutstandingCount = outstanding }, ct);
        return scheduleId;
    }
}
