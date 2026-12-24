using System.Collections.Immutable;
using System.Text;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Schedules;

/// <summary>
/// Conformance for <c>UpsertSchedule</c>: create/update/retime/preserve-pause, per-tenant and payload delivery for
/// PerOccurrence schedules, suspended-tenant guards, Declared vs Dynamic collision and redeploy protection, calendar
/// resolution, Permanent slot provisioning, and input validation across all providers.
/// </summary>
[ConformanceSpec(
    "schedule.upsert",
    "UpsertSchedule manages dynamic schedules and deploy isolation",
    Area = "Scheduling",
    Contract = "UpsertSchedule creates or updates dynamic schedules, enforces delivery, tenant, calendar, and origin guards, and survives redeploys."
)]
public sealed class UpsertScheduleSpec : ActaStorageTestBase<ConformanceFixture>
{
    private IJobs Jobs => Services.GetRequiredService<IJobs>();
    private ISchedules Schedules => Jobs.Schedules;
    private ITenants Tenants => Jobs.Tenants;
    private ICalendars Calendars => Jobs.Calendars;
    private INamespaces Namespaces => Jobs.Namespaces;

    [Fact(DisplayName = "Create, no-retime update preserving pause, capacity wake, and retime on timing change")]
    public async Task Create_update_preserve_pause_wake_and_retime()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobName = Unique("dyn-life");
        var defId = await RegisterDefAsync(jobName, ScheduledDelivery.PerOccurrence, ct: ct);
        var lookup = new ScheduleLookup(TestNamespace, jobName, "every-hour");

        var created = await Jobs.As("ops-user")
            .Schedules.UpsertAsync(
                lookup,
                new UpsertScheduleRequest(
                    Expression: "0 * * * *",
                    TimeZoneId: "UTC",
                    MisfireStrategy: MisfireStrategy.Skip,
                    MaxOutstanding: 1,
                    Description: "hourly report",
                    ReasonMessage: "initial create"
                ),
                ct
            );

        Assert.Equal(ControlAction.Applied, created.Action);
        Assert.True(created.Created);
        Assert.Equal(ScheduleStatus.Active, created.Status);
        Assert.NotNull(created.NextOccurrenceAtUtc);
        Assert.Equal(0, created.Version);

        var read = await Schedules.GetAsync(lookup, ct);
        Assert.NotNull(read);
        Assert.Equal(ScheduleOrigin.Dynamic, read.Origin);
        Assert.Null(read.TenantName);
        Assert.Null(read.InputFormat);
        Assert.Null(read.InputText);

        var createdEvent = Assert.Single(
            await Db.From<EventEntity>()
                .Where(e => e.NamespaceId == TestNamespaceId && e.DefinitionId == defId && e.EventCode == EventCode.ScheduleUpserted)
                .ToListAsync(ct)
        );
        Assert.Equal("ops-user", createdEvent.Actor);
        Assert.Equal("initial create", createdEvent.EventMessage);
        Assert.Equal("every-hour", EventDetail(createdEvent, "schedule"));
        Assert.Equal("true", EventDetail(createdEvent, "created"));

        // Pause the schedule with a timed window and verify a non-retiming update preserves pause and cursor.
        var until = FloorSeconds((await NowAsync(ct)).AddHours(2));
        var paused = await Schedules.PauseAsync(lookup, until, "maintenance", ct: ct);
        Assert.Equal(ControlAction.Applied, paused.Action);

        var updatedSameTiming = await Schedules.UpsertAsync(
            lookup,
            new UpsertScheduleRequest(
                Expression: "0 * * * *",
                TimeZoneId: "UTC",
                MisfireStrategy: MisfireStrategy.CatchUpLatest,
                MaxOutstanding: 3,
                Description: "updated description",
                ReasonMessage: "raise cap"
            ),
            ct
        );
        Assert.Equal(ControlAction.Applied, updatedSameTiming.Action);
        Assert.False(updatedSameTiming.Created);
        Assert.Equal(ScheduleStatus.Paused, updatedSameTiming.Status);
        Assert.Equal(until, updatedSameTiming.PausedUntilUtc);
        Assert.Equal(created.NextOccurrenceAtUtc, updatedSameTiming.NextOccurrenceAtUtc);
        Assert.Equal(paused.Version!.Value + 1, updatedSameTiming.Version);

        var storedConfig = await Db.From<ScheduleEntity>()
            .Where(s => s.DefinitionId == defId && s.ScheduleName == "every-hour")
            .SingleOrDefaultAsync(ct);
        Assert.Equal("maintenance", storedConfig!.PauseMessage);
        Assert.Equal(0, await CountDefinitionEventsAsync(defId, EventCode.ScheduleRetimed, ct));
        var upserts = await Db.From<EventEntity>()
            .Where(e => e.NamespaceId == TestNamespaceId && e.DefinitionId == defId && e.EventCode == EventCode.ScheduleUpserted)
            .ToListAsync(ct);
        // One event for the create and one for the update, in whichever order their ids fell.
        Assert.Equal(["false", "true"], upserts.Select(e => EventDetail(e, "created")).Order());

        // Resume, park in WaitingForCapacity, then bump MaxOutstanding without changing timing -> wakes immediately.
        Assert.Equal(ControlAction.Applied, (await Schedules.ResumeAsync(lookup, ct: ct)).Action);
        var farFuture = FloorSeconds((await NowAsync(ct)).AddHours(12));
        var capacity = new UpsertScheduleRequest(
            Expression: "0 * * * *",
            TimeZoneId: "UTC",
            MisfireStrategy: MisfireStrategy.CatchUpLatest,
            MaxOutstanding: 4
        );
        // Each setting that decides what a full schedule does wakes it by itself.
        UpsertScheduleRequest[] wakers =
        [
            capacity,
            capacity with
            {
                FullBehavior = ScheduleFullBehavior.Skip,
            },
            capacity with
            {
                FullBehavior = ScheduleFullBehavior.Skip,
                ExpireAfter = TimeSpan.FromSeconds(90),
                ExpireAction = ScheduleExpireAction.Continue,
            },
            capacity with
            {
                FullBehavior = ScheduleFullBehavior.Skip,
                ExpireAfter = TimeSpan.FromSeconds(120),
                ExpireAction = ScheduleExpireAction.Continue,
            },
            capacity with
            {
                FullBehavior = ScheduleFullBehavior.Skip,
                ExpireAfter = TimeSpan.FromSeconds(120),
                ExpireAction = ScheduleExpireAction.Pause,
            },
        ];
        foreach (var waker in wakers)
        {
            Assert.Equal(
                1,
                await Db.ExecuteRawAsync(
                    "UPDATE {schema}.schedules_state SET evaluation_status_code = 20, next_evaluation_at_utc = @p_eval WHERE schedule_id = @p_id",
                    ct,
                    ("@p_eval", farFuture),
                    ("@p_id", storedConfig.Id)
                )
            );

            Assert.Equal(ControlAction.Applied, (await Schedules.UpsertAsync(lookup, waker, ct)).Action);
            var stateAfterWake = await Db.From<ScheduleStateEntity>().Where(s => s.Id == storedConfig.Id).SingleOrDefaultAsync(ct);
            Assert.Equal(ScheduleEvaluationStatus.Scheduled, stateAfterWake!.EvaluationStatus);
            Assert.NotNull(stateAfterWake.NextEvaluationAtUtc);
            Assert.True(stateAfterWake.NextEvaluationAtUtc < farFuture);
        }
        var expiring = await Db.From<ScheduleEntity>().Where(s => s.Id == storedConfig.Id).SingleOrDefaultAsync(ct);
        Assert.Equal(120, expiring!.ExpireAfterSeconds);
        Assert.Equal(ScheduleExpireAction.Pause, expiring.ExpireAction);

        // Changing expression retimes the schedule and emits ScheduleRetimed + ScheduleUpserted.
        var retimed = await Schedules.UpsertAsync(
            lookup,
            new UpsertScheduleRequest(Expression: "*/15 * * * *", TimeZoneId: "UTC", MaxOutstanding: 4),
            ct
        );
        Assert.Equal(ControlAction.Applied, retimed.Action);
        Assert.False(retimed.Created);
        Assert.Equal(1, await CountDefinitionEventsAsync(defId, EventCode.ScheduleRetimed, ct));
    }

    [Fact(DisplayName = "Per-tenant and JSON input propagate on admission and trigger, with list filters and view projection")]
    public async Task Per_tenant_and_payload_propagate_on_admission_and_trigger()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobName = Unique("dyn-tenant");
        var defaultPayload = """{"region":"default"}"""u8.ToArray();
        var customPayload = """{"region":"eu-west"}"""u8.ToArray();
        var defId = await RegisterDefAsync(
            jobName,
            ScheduledDelivery.PerOccurrence,
            inputFormat: JobPayloadFormat.Json,
            defaultInput: defaultPayload,
            ct: ct
        );
        var tenantA = Unique("tenant-a");
        var tenantB = Unique("tenant-b");
        await Tenants.RegisterAsync(tenantA, ct: ct);
        await Tenants.RegisterAsync(tenantB, ct: ct);

        var lookupA = new ScheduleLookup(TestNamespace, jobName, "custom-a");
        var lookupB = new ScheduleLookup(TestNamespace, jobName, "inherit-b");

        Assert.Equal(
            ControlAction.Applied,
            (
                await Schedules.UpsertAsync(
                    lookupA,
                    new UpsertScheduleRequest(
                        Expression: "*/5 * * * *",
                        TenantName: tenantA,
                        Input: JobPayload.FromBytes(JobPayloadFormat.Json, customPayload),
                        MaxOutstanding: 2
                    ),
                    ct
                )
            ).Action
        );
        Assert.Equal(
            ControlAction.Applied,
            (
                await Schedules.UpsertAsync(
                    lookupB,
                    new UpsertScheduleRequest(Expression: "*/5 * * * *", TenantName: tenantB, Input: null, MaxOutstanding: 2),
                    ct
                )
            ).Action
        );

        // GetSchedule exposes origin, tenant, inputFormat, and decoded UTF-8 JSON inputText.
        var readA = await Schedules.GetAsync(lookupA, ct);
        Assert.NotNull(readA);
        Assert.Equal(ScheduleOrigin.Dynamic, readA.Origin);
        Assert.Equal(tenantA, readA.TenantName);
        Assert.Equal("json", readA.InputFormat);
        Assert.Equal("""{"region":"eu-west"}""", readA.InputText);

        var readB = await Schedules.GetAsync(lookupB, ct);
        Assert.NotNull(readB);
        Assert.Equal(ScheduleOrigin.Dynamic, readB.Origin);
        Assert.Equal(tenantB, readB.TenantName);
        Assert.Null(readB.InputFormat);
        Assert.Null(readB.InputText);

        // ListSchedules filters by Origin and TenantName and reports HasInput accurately.
        var filteredA = await Schedules.ListAsync(
            new ListSchedulesQuery(
                JobNamespace: TestNamespace,
                JobName: jobName,
                Origin: ScheduleOrigin.Dynamic,
                TenantName: tenantA,
                LiveOnly: false
            ),
            ct
        );
        var itemA = Assert.Single(filteredA.Items);
        Assert.Equal("custom-a", itemA.ScheduleName);
        Assert.Equal(ScheduleOrigin.Dynamic, itemA.Origin);
        Assert.Equal(tenantA, itemA.TenantName);
        Assert.True(itemA.HasInput);

        var filteredB = await Schedules.ListAsync(
            new ListSchedulesQuery(
                JobNamespace: TestNamespace,
                JobName: jobName,
                Origin: ScheduleOrigin.Dynamic,
                TenantName: tenantB,
                LiveOnly: false
            ),
            ct
        );
        var itemB = Assert.Single(filteredB.Items);
        Assert.False(itemB.HasInput);

        var declaredOnly = await Schedules.ListAsync(
            new ListSchedulesQuery(JobNamespace: TestNamespace, JobName: jobName, Origin: ScheduleOrigin.Declared, LiveOnly: false),
            ct
        );
        Assert.Empty(declaredOnly.Items);

        // schedules_view exposes schedule_origin, tenant_name, input_format, and input_text.
        await using (var conn = await Db.OpenConnectionAsync(ct))
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                $"SELECT schedule_origin, tenant_name, input_format, input_text FROM {Db.Qualify("schedules_view")} WHERE schedule_id = {readA.ScheduleId}";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            Assert.True(await reader.ReadAsync(ct));
            Assert.Equal("dynamic", reader.GetString(0));
            Assert.Equal(tenantA, reader.GetString(1));
            Assert.Equal("json", reader.GetString(2));
            Assert.Equal("""{"region":"eu-west"}""", reader.GetString(3));
            Assert.False(await reader.ReadAsync(ct));
        }

        // Manual TriggerAsync stamps tenant_id and custom/default input onto admitted PerOccurrence root jobs + events.
        var tenantRowA = await Db.From<TenantEntity>().Where(t => t.TenantName == tenantA).SingleOrDefaultAsync(ct);
        var tenantRowB = await Db.From<TenantEntity>().Where(t => t.TenantName == tenantB).SingleOrDefaultAsync(ct);
        Assert.NotNull(tenantRowA);
        Assert.NotNull(tenantRowB);

        var trigA = await Schedules.TriggerAsync(lookupA, ct: ct);
        Assert.Equal(ControlAction.Applied, trigA.Action);
        var jobA = await Db.From<JobEntity>().Where(j => j.JobRef == trigA.JobRef!.Value.Value).SingleOrDefaultAsync(ct);
        Assert.NotNull(jobA);
        Assert.Equal(tenantRowA.Id, jobA.TenantId);
        Assert.Equal(JobPayloadFormat.Json.Id, jobA.InputFormatId);
        Assert.Equal("""{"region":"eu-west"}""", Encoding.UTF8.GetString(jobA.Input!));

        var trigB = await Schedules.TriggerAsync(lookupB, ct: ct);
        Assert.Equal(ControlAction.Applied, trigB.Action);
        var jobB = await Db.From<JobEntity>().Where(j => j.JobRef == trigB.JobRef!.Value.Value).SingleOrDefaultAsync(ct);
        Assert.NotNull(jobB);
        Assert.Equal(tenantRowB.Id, jobB.TenantId);
        Assert.Equal(JobPayloadFormat.Json.Id, jobB.InputFormatId);
        Assert.Equal("""{"region":"default"}""", Encoding.UTF8.GetString(jobB.Input!));

        // Automatic admission via ListDueSchedules + ScheduleAdmitter.Plan + AdmitScheduleFirings also propagates tenant & input.
        var now = FloorSeconds(await NowAsync(ct));
        var dueAt = now.AddMinutes(-1);
        Assert.Equal(
            1,
            await Db.ExecuteRawAsync(
                "UPDATE {schema}.schedules_state SET next_occurrence_at_utc = @p_due, next_evaluation_at_utc = @p_due WHERE schedule_id = @p_id",
                ct,
                ("@p_due", dueAt),
                ("@p_id", readA.ScheduleId)
            )
        );
        // B runs on the real clock, so a five-minute boundary inside the test would make it due too.
        Assert.Equal(
            1,
            await Db.ExecuteRawAsync(
                "UPDATE {schema}.schedules_state SET next_occurrence_at_utc = @p_later, next_evaluation_at_utc = @p_later WHERE schedule_id = @p_id",
                ct,
                ("@p_later", now.AddDays(1)),
                ("@p_id", readB.ScheduleId)
            )
        );

        var plan = await PlanAsync(now, ct);
        var group = Assert.Single(plan.Groups);
        Assert.True(group.Admit);
        var admitted = Assert.Single((await AdmitAsync(plan, ct)).Groups);
        Assert.True(admitted.Applied);

        var rootsA = await Db.From<JobEntity>().Where(j => j.ScheduleId == readA.ScheduleId).ToListAsync(ct);
        Assert.Equal(2, rootsA.Count);
        Assert.All(rootsA, r =>
        {
            Assert.Equal(tenantRowA.Id, r.TenantId);
            Assert.Equal(JobPayloadFormat.Json.Id, r.InputFormatId);
            Assert.Equal("""{"region":"eu-west"}""", Encoding.UTF8.GetString(r.Input!));
        });

        var admittedEvent = Assert.Single(
            await Db.From<EventEntity>()
                .Where(e => e.NamespaceId == TestNamespaceId && e.DefinitionId == defId && e.EventCode == EventCode.ScheduleAdmitted)
                .ToListAsync(ct)
        );
        Assert.Equal(tenantRowA.Id, admittedEvent.TenantId);

        // Pause and resume events on a tenant-bearing dynamic schedule also stamp tenant_id.
        Assert.Equal(ControlAction.Applied, (await Schedules.PauseAsync(lookupA, ct: ct)).Action);
        Assert.Equal(ControlAction.Applied, (await Schedules.ResumeAsync(lookupA, ct: ct)).Action);
        var pausedEvent = Assert.Single(
            await Db.From<EventEntity>()
                .Where(e => e.NamespaceId == TestNamespaceId && e.DefinitionId == defId && e.EventCode == EventCode.SchedulePaused)
                .ToListAsync(ct)
        );
        var resumedEvent = Assert.Single(
            await Db.From<EventEntity>()
                .Where(e => e.NamespaceId == TestNamespaceId && e.DefinitionId == defId && e.EventCode == EventCode.ScheduleResumed)
                .ToListAsync(ct)
        );
        Assert.Equal(tenantRowA.Id, pausedEvent.TenantId);
        Assert.Equal(tenantRowA.Id, resumedEvent.TenantId);
    }

    [Fact(DisplayName = "Suspended tenant blocks horizon, automatic admission, trigger, and upsert; resuming restores admission")]
    public async Task Suspended_tenant_blocks_admission_trigger_and_upsert_until_resumed()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobName = Unique("dyn-susp-t");
        await RegisterDefAsync(jobName, ScheduledDelivery.PerOccurrence, ct: ct);
        var tenant = Unique("susp-co");
        await Tenants.RegisterAsync(tenant, ct: ct);
        var lookup = new ScheduleLookup(TestNamespace, jobName, "per-tenant");

        Assert.Equal(
            ControlAction.Applied,
            (
                await Schedules.UpsertAsync(
                    lookup,
                    new UpsertScheduleRequest(Expression: "*/5 * * * *", MisfireStrategy: MisfireStrategy.CatchUpOnce, TenantName: tenant),
                    ct
                )
            ).Action
        );
        var schedule = await Schedules.GetAsync(lookup, ct);
        Assert.NotNull(schedule);

        // Move schedule due in the past, then suspend the tenant.
        var now = FloorSeconds(await NowAsync(ct));
        Assert.Equal(
            1,
            await Db.ExecuteRawAsync(
                "UPDATE {schema}.schedules_state SET next_occurrence_at_utc = @p_due, next_evaluation_at_utc = @p_due WHERE schedule_id = @p_id",
                ct,
                ("@p_due", now.AddMinutes(-2)),
                ("@p_id", schedule.ScheduleId)
            )
        );
        Assert.Equal(ControlAction.Applied, (await Tenants.SuspendAsync(tenant, reasonMessage: "billing hold", ct: ct)).Action);

        // Suspending the tenant parks schedules_state.next_evaluation_at_utc = NULL so due scans skip it outright,
        // while preserving next_occurrence_at_utc for misfire evaluation on resume.
        var parkedState = await Db.From<ScheduleStateEntity>().Where(s => s.Id == schedule.ScheduleId).SingleOrDefaultAsync(ct);
        Assert.NotNull(parkedState);
        Assert.Null(parkedState.NextEvaluationAtUtc);
        Assert.NotNull(parkedState.NextOccurrenceAtUtc);

        // Horizon and due list skip the suspended tenant's schedule cleanly (zero hot-looping).
        var horizon = await Services
            .GetRequiredService<GetScheduleHorizonHandler>()
            .HandleAsync(new GetScheduleHorizonQuery(TestNamespaceId), ct);
        Assert.Null(horizon.NextEvaluationAtUtc);

        var due = await Services
            .GetRequiredService<ListDueSchedulesHandler>()
            .HandleAsync(new ListDueSchedulesQuery(TestNamespaceId, now, 100), ct);
        Assert.Empty(due.Schedules);

        // Trigger and Upsert against the suspended tenant both reject.
        Assert.Equal(ControlAction.Rejected, (await Schedules.TriggerAsync(lookup, ct: ct)).Action);
        Assert.Equal(
            ControlAction.Rejected,
            (await Schedules.UpsertAsync(lookup, new UpsertScheduleRequest(Expression: "*/10 * * * *", TenantName: tenant), ct)).Action
        );

        // Resuming the tenant restores next_evaluation_at_utc and makes the schedule visible to horizon & admission again.
        Assert.Equal(ControlAction.Applied, (await Tenants.ResumeAsync(tenant, reasonMessage: "paid", ct: ct)).Action);
        var resumedState = await Db.From<ScheduleStateEntity>().Where(s => s.Id == schedule.ScheduleId).SingleOrDefaultAsync(ct);
        Assert.NotNull(resumedState);
        Assert.NotNull(resumedState.NextEvaluationAtUtc);

        var resumedHorizon = await Services
            .GetRequiredService<GetScheduleHorizonHandler>()
            .HandleAsync(new GetScheduleHorizonQuery(TestNamespaceId), ct);
        Assert.NotNull(resumedHorizon.NextEvaluationAtUtc);

        var plan = await PlanAsync(now, ct);
        var applied = Assert.Single((await AdmitAsync(plan, ct)).Groups);
        Assert.True(applied.Applied);
        Assert.Single(await Db.From<JobEntity>().Where(j => j.ScheduleId == schedule.ScheduleId).ToListAsync(ct));
    }

    [Fact(DisplayName = "Declared schedules reject runtime upsert, redeploys preserve dynamic schedules, and deploy name collisions fail")]
    public async Task Declared_and_dynamic_schedules_are_isolated_and_collisions_fail()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobName = Unique("dyn-deploy");
        var defId = await RegisterDefAsync(jobName, ScheduledDelivery.PerOccurrence, ct: ct);
        var cursor = FloorSeconds((await NowAsync(ct)).AddHours(4));

        // Register a Declared schedule via RegisterSchedules.
        await ScheduleTestOps.RegisterAsync(
            Services,
            [
                new DefinitionSchedules(
                    TestNamespaceId,
                    defId,
                    0,
                    ReadOnlyMemory<byte>.Empty,
                    ScheduledDelivery.PerOccurrence,
                    [new SlotSchedule("declared-one", "*/5 * * * *", null, MisfireStrategy.Skip, ScheduleExpressionKind.Cron, null, cursor)]
                ),
            ],
            ct
        );

        // Upserting a Declared schedule at runtime is rejected.
        var rejected = await Schedules.UpsertAsync(
            new ScheduleLookup(TestNamespace, jobName, "declared-one"),
            new UpsertScheduleRequest(Expression: "*/10 * * * *"),
            ct
        );
        Assert.Equal(ControlAction.Rejected, rejected.Action);

        // Create a Dynamic schedule on the same definition.
        var dynLookup = new ScheduleLookup(TestNamespace, jobName, "dynamic-one");
        Assert.Equal(
            ControlAction.Applied,
            (await Schedules.UpsertAsync(dynLookup, new UpsertScheduleRequest(Expression: "*/15 * * * *"), ct)).Action
        );

        // Re-deploying with an empty declared schedule list orphans "declared-one" but leaves "dynamic-one" untouched and Active.
        await ScheduleTestOps.RegisterAsync(
            Services,
            [new DefinitionSchedules(TestNamespaceId, defId, 0, ReadOnlyMemory<byte>.Empty, ScheduledDelivery.PerOccurrence, [])],
            ct
        );

        var declaredRow = await Db.From<ScheduleEntity>()
            .Where(s => s.DefinitionId == defId && s.ScheduleName == "declared-one")
            .SingleOrDefaultAsync(ct);
        Assert.Equal(ScheduleStatus.Orphaned, declaredRow!.Status);

        var dynamicAfter = await Schedules.GetAsync(dynLookup, ct);
        Assert.NotNull(dynamicAfter);
        Assert.Equal(ScheduleOrigin.Dynamic, dynamicAfter.Origin);
        Assert.Equal(ScheduleStatus.Active, dynamicAfter.Status);

        // Deploying a descriptor that declares a schedule colliding with "dynamic-one" fails explicitly in CatalogRegistrar.
        var collidingDef = MakeDef(jobName, ScheduledDelivery.PerOccurrence) with
        {
            Schedules =
            [
                new ScheduleDescriptor(
                    jobName,
                    "dynamic-one",
                    "*/5 * * * *",
                    null,
                    MisfireStrategy.Skip,
                    ScheduleExpressionKind.Cron,
                    null,
                    []
                ),
            ],
        };
        var registrar = new CatalogRegistrar(
            Services.GetRequiredService<DefinitionsOperations>(),
            Services.GetRequiredService<SchedulesOperations>(),
            Services.GetRequiredService<IJobPayloadSerializerRegistry>(),
            Services.GetRequiredService<IOptions<JobsOptions>>(),
            Services.GetRequiredService<CalendarsOperations>()
        );
        var registration = new WorkerRegistration(TestNamespace, null, null, new JobDescriptorManifest(TestNamespace, [collidingDef]), []);
        var now = await NowAsync(ct);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await Db.RunInTransactionAsync(
                async (tx, token) =>
                {
                    await registrar.RegisterAsync(registration, TestNamespaceId, [collidingDef], "1.0.0", now, tx, token);
                    return true;
                },
                commit: static _ => false,
                ct
            )
        );
        Assert.Contains("dynamic-one", ex.Message, StringComparison.Ordinal);
        Assert.Contains("dynamic", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact(DisplayName = "Calendar-backed dynamic schedules validate published occurrence and availability calendars")]
    public async Task Calendar_backed_dynamic_schedule_and_missing_calendar_rejection()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobName = Unique("dyn-cal");
        await RegisterDefAsync(jobName, ScheduledDelivery.PerOccurrence, ct: ct);
        var lookup = new ScheduleLookup(TestNamespace, jobName, "by-cal");

        // Missing occurrence calendar rejects.
        var missing = await Schedules.UpsertAsync(lookup, new UpsertScheduleRequest(Calendar: "no-such-cal"), ct);
        Assert.Equal(ControlAction.Rejected, missing.Action);

        // Draft-only calendar rejects until published.
        var occCal = new CalendarLookup(TestNamespace, Unique("occ-cal"));
        var draft = await Calendars.SaveDraftAsync(
            occCal,
            CalendarRole.Occurrence,
            """{"kind":"daily-local-time","timeZone":"UTC","times":["09:00"]}""",
            ct: ct
        );
        Assert.Equal(ControlAction.Applied, draft.Action);
        Assert.Equal(
            ControlAction.Rejected,
            (await Schedules.UpsertAsync(lookup, new UpsertScheduleRequest(Calendar: occCal.CalendarName), ct)).Action
        );

        Assert.Equal(ControlAction.Applied, (await Calendars.PublishAsync(occCal, draft.Version!.Value, ct: ct)).Action);

        var availCal = new CalendarLookup(TestNamespace, Unique("avail-cal"));
        var availDraft = await Calendars.SaveDraftAsync(
            availCal,
            CalendarRole.Availability,
            """{"kind":"weekly-availability","timeZone":"UTC","weekly":[{"days":["Monday","Tuesday","Wednesday","Thursday","Friday"],"windows":[["08:00","18:00"]]}]}""",
            ct: ct
        );
        Assert.Equal(ControlAction.Applied, (await Calendars.PublishAsync(availCal, availDraft.Version!.Value, ct: ct)).Action);

        var calTenant = Unique("cal-tenant");
        await Tenants.RegisterAsync(calTenant, ct: ct);
        var created = await Schedules.UpsertAsync(
            lookup,
            new UpsertScheduleRequest(
                Calendar: occCal.CalendarName,
                Availability: availCal.CalendarName,
                TimeZoneId: "UTC",
                TenantName: calTenant
            ),
            ct
        );
        Assert.Equal(ControlAction.Applied, created.Action);
        Assert.True(created.Created);
        Assert.NotNull(created.NextOccurrenceAtUtc);

        var read = await Schedules.GetAsync(lookup, ct);
        Assert.NotNull(read);
        Assert.Equal(ScheduleExpressionKind.Calendar, read.ExpressionKind);
        Assert.Equal(occCal.CalendarName, read.Expression);
        Assert.Equal(availCal.CalendarName, read.AvailabilityCalendarName);

        // Publishing a new calendar version retimes the tenant-bearing dynamic schedule and stamps tenant_id on the event.
        var v2 = await Calendars.SaveDraftAsync(
            occCal,
            CalendarRole.Occurrence,
            """{"kind":"daily-local-time","timeZone":"UTC","times":["11:00"]}""",
            ct: ct
        );
        Assert.Equal(ControlAction.Applied, (await Calendars.PublishAsync(occCal, v2.Version!.Value, ct: ct)).Action);
        var calTenantRow = await Db.From<TenantEntity>().Where(t => t.TenantName == calTenant).SingleOrDefaultAsync(ct);
        var calRetimed = Assert.Single(
            await Db.From<EventEntity>()
                .Where(e =>
                    e.NamespaceId == TestNamespaceId && e.DefinitionId == read.DefinitionId && e.EventCode == EventCode.ScheduleRetimed
                )
                .ToListAsync(ct)
        );
        Assert.Equal(calTenantRow!.Id, calRetimed.TenantId);

        // A valid cron paired with a non-intersecting availability window rejects cleanly instead of throwing.
        var nonIntersecting = await Schedules.UpsertAsync(
            new ScheduleLookup(TestNamespace, jobName, "no-overlap"),
            new UpsertScheduleRequest(Expression: "0 2 * * *", Availability: availCal.CalendarName, TimeZoneId: "UTC"),
            ct
        );
        Assert.Equal(ControlAction.Rejected, nonIntersecting.Action);
        Assert.False(string.IsNullOrWhiteSpace(nonIntersecting.Reason));

        // A huge valid interval that exceeds DateTime.MaxValue persists as Exhausted without throwing.
        var hugeInterval = await Schedules.UpsertAsync(
            new ScheduleLookup(TestNamespace, jobName, "far-interval"),
            new UpsertScheduleRequest(Expression: "P3000000D"),
            ct
        );
        Assert.Equal(ControlAction.Applied, hugeInterval.Action);
        Assert.Null(hugeInterval.NextOccurrenceAtUtc);

        // Blank TimeZoneId normalizes to UTC; valid IANA zones persist verbatim.
        var blankTz = new ScheduleLookup(TestNamespace, jobName, "blank-tz");
        Assert.Equal(
            ControlAction.Applied,
            (await Schedules.UpsertAsync(blankTz, new UpsertScheduleRequest(Expression: "0 9 * * *", TimeZoneId: "  "), ct)).Action
        );
        Assert.Equal("UTC", (await Schedules.GetAsync(blankTz, ct))!.TimeZoneId);

        var ianaTz = new ScheduleLookup(TestNamespace, jobName, "ny-tz");
        Assert.Equal(
            ControlAction.Applied,
            (
                await Schedules.UpsertAsync(ianaTz, new UpsertScheduleRequest(Expression: "0 9 * * *", TimeZoneId: "America/New_York"), ct)
            ).Action
        );
        Assert.Equal("America/New_York", (await Schedules.GetAsync(ianaTz, ct))!.TimeZoneId);
    }

    [Fact(
        DisplayName = "Permanent dynamic schedules create an Idle slot on demand and reject per-schedule payload, tenant, cap, or deadline"
    )]
    public async Task Permanent_dynamic_schedule_creates_slot_and_enforces_guards()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobName = Unique("dyn-perm");
        var defaultPayload = """{"v":1}"""u8.ToArray();
        await RegisterDefAsync(
            jobName,
            ScheduledDelivery.Permanent,
            inputFormat: JobPayloadFormat.Json,
            defaultInput: defaultPayload,
            ct: ct
        );
        var lookup = new ScheduleLookup(TestNamespace, jobName, "slot-dyn");

        // Reject per-schedule tenant, per-schedule input, and MaxOutstanding != 1.
        AssertRejected(
            await Schedules.UpsertAsync(lookup, new UpsertScheduleRequest(Expression: "*/5 * * * *", TenantName: "acme"), ct),
            "Permanent schedules cannot carry a per-schedule tenant."
        );
        AssertRejected(
            await Schedules.UpsertAsync(
                lookup,
                new UpsertScheduleRequest(Expression: "*/5 * * * *", Input: JobPayload.FromBytes(JobPayloadFormat.Json, defaultPayload)),
                ct
            ),
            "Permanent schedules cannot carry a per-schedule input."
        );
        AssertRejected(
            await Schedules.UpsertAsync(lookup, new UpsertScheduleRequest(Expression: "*/5 * * * *", MaxOutstanding: 2), ct),
            "Permanent schedules require MaxOutstanding = 1."
        );

        // Creating a valid Permanent dynamic schedule creates the Idle slot on demand.
        var created = await Schedules.UpsertAsync(lookup, new UpsertScheduleRequest(Expression: "*/5 * * * *"), ct);
        Assert.Equal(ControlAction.Applied, created.Action);
        Assert.True(created.Created);

        var slotId = await ScheduleTestOps.SlotIdAsync(Db, TestNamespace, jobName, ct);
        var slot = await ReadJobAsync(slotId, ct);
        Assert.Equal(JobStatus.Idle, slot.Status);

        var triggered = await Schedules.TriggerAsync(lookup, ct: ct);
        Assert.Equal(ControlAction.Applied, triggered.Action);
        Assert.Equal(JobStatus.Ready, (await ReadJobAsync(slotId, ct)).Status);

        // Permanent definition with deadline or missing default input is rejected.
        var deadlineJob = Unique("dyn-perm-dl");
        await RegisterDefAsync(deadlineJob, ScheduledDelivery.Permanent, deadlineSeconds: 60, ct: ct);
        AssertRejected(
            await Schedules.UpsertAsync(
                new ScheduleLookup(TestNamespace, deadlineJob, "s1"),
                new UpsertScheduleRequest(Expression: "*/5 * * * *"),
                ct
            ),
            "Permanent schedules cannot be added to a definition with a deadline."
        );

        var noDefaultJob = Unique("dyn-perm-nodef");
        await RegisterDefAsync(noDefaultJob, ScheduledDelivery.Permanent, inputFormat: JobPayloadFormat.Json, defaultInput: null, ct: ct);
        AssertRejected(
            await Schedules.UpsertAsync(
                new ScheduleLookup(TestNamespace, noDefaultJob, "s1"),
                new UpsertScheduleRequest(Expression: "*/5 * * * *"),
                ct
            ),
            $"Job '{noDefaultJob}' takes an input and declares no default input, so a Permanent schedule cannot be created."
        );

        // Permanent definition with TenantRequirement = Required is rejected (permanent slots carry no tenant).
        var reqTenantPermJob = Unique("dyn-perm-treq");
        await RegisterDefAsync(reqTenantPermJob, ScheduledDelivery.Permanent, tenantRequirement: TenantRequirement.Required, ct: ct);
        AssertRejected(
            await Schedules.UpsertAsync(
                new ScheduleLookup(TestNamespace, reqTenantPermJob, "s1"),
                new UpsertScheduleRequest(Expression: "*/5 * * * *"),
                ct
            ),
            $"Job '{reqTenantPermJob}' requires a tenant, which cannot be paired with Permanent scheduled delivery."
        );
    }

    [Fact(DisplayName = "Hard-deleting a Permanent dynamic schedule after planning prevents a ghost firing on admission")]
    public async Task Removed_permanent_dynamic_schedule_cannot_ghost_fire_a_stale_admission_plan()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobName = Unique("dyn-perm-ghost");
        await RegisterDefAsync(jobName, ScheduledDelivery.Permanent, ct: ct);
        var lookup = new ScheduleLookup(TestNamespace, jobName, "will-remove");

        Assert.Equal(
            ControlAction.Applied,
            (
                await Schedules.UpsertAsync(
                    lookup,
                    new UpsertScheduleRequest(Expression: "*/5 * * * *", MisfireStrategy: MisfireStrategy.CatchUpOnce),
                    ct
                )
            ).Action
        );

        var schedule = await Schedules.GetAsync(lookup, ct);
        Assert.NotNull(schedule);
        var slotId = await ScheduleTestOps.SlotIdAsync(Db, TestNamespace, jobName, ct);

        var now = FloorSeconds(await NowAsync(ct));
        Assert.Equal(
            1,
            await Db.ExecuteRawAsync(
                "UPDATE {schema}.schedules_state SET next_occurrence_at_utc = @p_due, next_evaluation_at_utc = @p_due WHERE schedule_id = @p_id",
                ct,
                ("@p_due", now.AddMinutes(-1)),
                ("@p_id", schedule.ScheduleId)
            )
        );

        // Plan before removal: the group plans to admit the Idle slot.
        var plan = await PlanAsync(now, ct);
        var plannedGroup = Assert.Single(plan.Groups);
        Assert.True(plannedGroup.Admit);
        Assert.Equal(slotId, plannedGroup.JobId);

        // Hard-delete the Permanent dynamic schedule before AdmitScheduleFirings lands.
        Assert.Equal(ControlAction.Applied, (await Schedules.RemoveAsync(lookup, reasonMessage: "deleted before admit", ct: ct)).Action);

        // Admission must reject the stale group instead of ghost-firing the Idle slot.
        var result = Assert.Single((await AdmitAsync(plan, ct)).Groups);
        Assert.False(result.Applied);
        Assert.Equal(JobStatus.Idle, (await ReadJobAsync(slotId, ct)).Status);
        Assert.Empty(await Db.From<CheckpointEntity>().Where(c => c.JobId == slotId && c.Kind == CheckpointKind.Firing).ToListAsync(ct));
        Assert.Equal(0, await CountEventsAsync(slotId, EventCode.ScheduleAdmitted, ct));
    }

    [Fact(DisplayName = "Validation and status guards enforce tenant policy, retired/laned/suspended state, and input rules")]
    public async Task Validation_and_status_guards_hold()
    {
        var ct = TestContext.Current.CancellationToken;

        // Reserved sys names and invalid arguments throw ArgumentException eagerly.
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Schedules.UpsertAsync(new ScheduleLookup("sys", "job", "s1"), new UpsertScheduleRequest(Expression: "*/5 * * * *"), ct)
        );
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Schedules.UpsertAsync(
                new ScheduleLookup(TestNamespace, "sys.job", "s1"),
                new UpsertScheduleRequest(Expression: "*/5 * * * *"),
                ct
            )
        );
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Schedules.UpsertAsync(
                new ScheduleLookup(TestNamespace, "job", "sys.s1"),
                new UpsertScheduleRequest(Expression: "*/5 * * * *"),
                ct
            )
        );
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Schedules.UpsertAsync(new ScheduleLookup(TestNamespace, "job", "s1"), new UpsertScheduleRequest(), ct)
        );
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Schedules.UpsertAsync(
                new ScheduleLookup(TestNamespace, "job", "s1"),
                new UpsertScheduleRequest(Expression: "*/5 * * * *", Calendar: "cal"),
                ct
            )
        );
        foreach (var rejectedCron in new[] { "not a cron", "H * * * *", "H/15 * * * *", "0 H * * *", "H * * * * *" })
        {
            await Assert.ThrowsAsync<ArgumentException>(() =>
                Schedules.UpsertAsync(
                    new ScheduleLookup(TestNamespace, "job", "s1"),
                    new UpsertScheduleRequest(Expression: rejectedCron),
                    ct
                )
            );
        }
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Schedules.UpsertAsync(new ScheduleLookup(TestNamespace, "job", "s1"), new UpsertScheduleRequest(Expression: "500ms"), ct)
        );
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Schedules.UpsertAsync(new ScheduleLookup(TestNamespace, "job", "s1"), new UpsertScheduleRequest(Expression: "5x"), ct)
        );
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Schedules.UpsertAsync(
                new ScheduleLookup(TestNamespace, "job", "s1"),
                new UpsertScheduleRequest(Expression: "*/5 * * * *", TenantName: "sys.tenant"),
                ct
            )
        );
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Schedules.UpsertAsync(
                new ScheduleLookup(TestNamespace, "job", "s1"),
                new UpsertScheduleRequest(Expression: "*/5 * * * *", TimeZoneId: "../etc/passwd"),
                ct
            )
        );
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Schedules.UpsertAsync(
                new ScheduleLookup(TestNamespace, "job", "s1"),
                new UpsertScheduleRequest(Expression: "5m", TimeZoneId: "../etc/passwd"),
                ct
            )
        );
        foreach (var rejectedTz in new[] { "Central European Standard Time", "Eastern Standard Time", "localtime", "GMT" })
        {
            await Assert.ThrowsAsync<ArgumentException>(() =>
                Schedules.UpsertAsync(
                    new ScheduleLookup(TestNamespace, "job", "s1"),
                    new UpsertScheduleRequest(Expression: "0 9 * * *", TimeZoneId: rejectedTz),
                    ct
                )
            );
        }
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Schedules.UpsertAsync(new ScheduleLookup(TestNamespace, "job", "s1"), new UpsertScheduleRequest(Calendar: "sys.cal"), ct)
        );
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Schedules.UpsertAsync(
                new ScheduleLookup(TestNamespace, "job", "s1"),
                new UpsertScheduleRequest(Expression: "*/5 * * * *", Availability: "sys.avail"),
                ct
            )
        );
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Schedules.UpsertAsync(
                new ScheduleLookup(TestNamespace, "job", "s1"),
                new UpsertScheduleRequest(
                    Expression: "*/5 * * * *",
                    StartAtUtc: new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(5)
                ),
                ct
            )
        );
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Schedules.UpsertAsync(
                new ScheduleLookup(TestNamespace, "job", "s1"),
                new UpsertScheduleRequest(
                    Expression: "*/5 * * * *",
                    StartAtUtc: new DateTimeOffset(2027, 1, 2, 0, 0, 0, TimeSpan.Zero),
                    EndBeforeUtc: new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero)
                ),
                ct
            )
        );
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Schedules.UpsertAsync(
                new ScheduleLookup(TestNamespace, "job", "s1"),
                new UpsertScheduleRequest(Expression: "*/5 * * * *", ExpireAfter: TimeSpan.FromMinutes(5)),
                ct
            )
        );

        // An expiry is a positive whole number of seconds with a defined action.
        (TimeSpan After, ScheduleExpireAction Action)[] badExpiries =
        [
            (TimeSpan.Zero, ScheduleExpireAction.Continue),
            (TimeSpan.FromSeconds(-1), ScheduleExpireAction.Continue),
            (TimeSpan.FromMilliseconds(1500), ScheduleExpireAction.Continue),
            (TimeSpan.FromSeconds(int.MaxValue + 1L), ScheduleExpireAction.Continue),
            (TimeSpan.FromMinutes(1), ScheduleExpireAction.Unspecified),
        ];
        foreach (var (after, action) in badExpiries)
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                Schedules.UpsertAsync(
                    new ScheduleLookup(TestNamespace, "job", "s1"),
                    new UpsertScheduleRequest(Expression: "*/5 * * * *", ExpireAfter: after, ExpireAction: action),
                    ct
                )
            );
        }

        // Missing definition returns NotFound.
        var missing = await Schedules.UpsertAsync(
            new ScheduleLookup(TestNamespace, Unique("missing"), "s1"),
            new UpsertScheduleRequest(Expression: "*/5 * * * *"),
            ct
        );
        Assert.Equal(ControlAction.NotFound, missing.Action);
        Assert.False(missing.Created);

        // Tenant Required / Forbidden and input-required without default input.
        var reqJob = Unique("t-req");
        await RegisterDefAsync(reqJob, ScheduledDelivery.PerOccurrence, tenantRequirement: TenantRequirement.Required, ct: ct);
        AssertRejected(
            await Schedules.UpsertAsync(
                new ScheduleLookup(TestNamespace, reqJob, "s1"),
                new UpsertScheduleRequest(Expression: "*/5 * * * *"),
                ct
            ),
            $"Job '{reqJob}' requires a tenant."
        );

        var forbJob = Unique("t-forb");
        await RegisterDefAsync(forbJob, ScheduledDelivery.PerOccurrence, tenantRequirement: TenantRequirement.Forbidden, ct: ct);
        AssertRejected(
            await Schedules.UpsertAsync(
                new ScheduleLookup(TestNamespace, forbJob, "s1"),
                new UpsertScheduleRequest(Expression: "*/5 * * * *", TenantName: "acme"),
                ct
            ),
            $"Job '{forbJob}' forbids a tenant."
        );

        var lanedJob = Unique("laned");
        await RegisterDefAsync(lanedJob, ScheduledDelivery.PerOccurrence, lane: "serial", ct: ct);
        AssertRejected(
            await Schedules.UpsertAsync(
                new ScheduleLookup(TestNamespace, lanedJob, "s1"),
                new UpsertScheduleRequest(Expression: "*/5 * * * *"),
                ct
            ),
            $"Job '{lanedJob}' declares a lane; laned definitions cannot have recurring schedules."
        );

        var needsInput = Unique("needs-in");
        await RegisterDefAsync(needsInput, ScheduledDelivery.PerOccurrence, inputFormat: JobPayloadFormat.Json, defaultInput: null, ct: ct);
        AssertRejected(
            await Schedules.UpsertAsync(
                new ScheduleLookup(TestNamespace, needsInput, "s1"),
                new UpsertScheduleRequest(Expression: "*/5 * * * *"),
                ct
            ),
            $"Job '{needsInput}' requires an input because its definition declares no default input."
        );

        // A per-schedule input is the definition's format, and a job that takes none accepts only none.
        var plainJob = Unique("dyn-no-input");
        var plainId = await RegisterDefAsync(plainJob, ScheduledDelivery.PerOccurrence, ct: ct);
        var jsonJob = Unique("dyn-json-input");
        await RegisterDefAsync(
            jsonJob,
            ScheduledDelivery.PerOccurrence,
            inputFormat: JobPayloadFormat.Json,
            defaultInput: """{"v":0}"""u8.ToArray(),
            ct: ct
        );
        var json = JobPayload.FromBytes(JobPayloadFormat.Json, """{"k":"v"}"""u8.ToArray());

        AssertRejected(
            await Schedules.UpsertAsync(
                new ScheduleLookup(TestNamespace, plainJob, "s1"),
                new UpsertScheduleRequest(Expression: "*/5 * * * *", Input: json),
                ct
            ),
            $"Job '{plainJob}' takes no input."
        );
        AssertRejected(
            await Schedules.UpsertAsync(
                new ScheduleLookup(TestNamespace, jsonJob, "s1"),
                new UpsertScheduleRequest(Expression: "*/5 * * * *", Input: JobPayload.FromBytes(JobPayloadFormat.Bytes, [1, 2, 3])),
                ct
            ),
            $"Job '{jsonJob}' expects input format {JobPayloadFormat.Json.Id}, not {JobPayloadFormat.Bytes.Id}."
        );

        var none = await Schedules.UpsertAsync(
            new ScheduleLookup(TestNamespace, plainJob, "s1"),
            new UpsertScheduleRequest(Expression: "*/5 * * * *", Input: JobPayload.None),
            ct
        );
        Assert.Equal(ControlAction.Applied, none.Action);
        var storedNone = await Db.From<ScheduleEntity>()
            .Where(s => s.DefinitionId == plainId && s.ScheduleName == "s1")
            .SingleOrDefaultAsync(ct);
        Assert.Null(storedNone!.Input);

        // Retired definition returns NotFound.
        var retiredJob = Unique("retiring");
        await RegisterDefAsync(retiredJob, ScheduledDelivery.PerOccurrence, ct: ct);
        Assert.Equal(
            ControlAction.Applied,
            (await Jobs.Definitions.RetireAsync(TestNamespace, retiredJob, expectedVersion: 0, ct: ct)).Action
        );
        Assert.Equal(
            ControlAction.NotFound,
            (
                await Schedules.UpsertAsync(
                    new ScheduleLookup(TestNamespace, retiredJob, "s1"),
                    new UpsertScheduleRequest(Expression: "*/5 * * * *"),
                    ct
                )
            ).Action
        );

        // Suspended namespace rejects dynamic schedule creation.
        var activeJob = Unique("susp-ns-job");
        await RegisterDefAsync(activeJob, ScheduledDelivery.PerOccurrence, ct: ct);
        Assert.Equal(ControlAction.Applied, (await Namespaces.SuspendAsync(TestNamespace, ct: ct)).Action);
        try
        {
            AssertRejected(
                await Schedules.UpsertAsync(
                    new ScheduleLookup(TestNamespace, activeJob, "s1"),
                    new UpsertScheduleRequest(Expression: "*/5 * * * *"),
                    ct
                ),
                $"Namespace '{TestNamespace}' is suspended."
            );
        }
        finally
        {
            await Namespaces.ResumeAsync(TestNamespace, ct: ct);
        }
    }

    [Fact(DisplayName = "UpsertSchedule rejects unregistered tenants without auto-creating tenant rows")]
    public async Task Upsert_rejects_unregistered_tenant_without_creating_row()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobName = Unique("dyn-no-auto-tenant");
        await RegisterDefAsync(jobName, ScheduledDelivery.PerOccurrence, ct: ct);
        var unknownTenant = Unique("ghost-tenant");
        var lookup = new ScheduleLookup(TestNamespace, jobName, "per-ghost");

        var rejected = await Schedules.UpsertAsync(
            lookup,
            new UpsertScheduleRequest(Expression: "*/5 * * * *", TenantName: unknownTenant),
            ct
        );
        Assert.Equal(ControlAction.Rejected, rejected.Action);
        Assert.False(rejected.Created);
        Assert.Null(rejected.Version);
        Assert.False(string.IsNullOrWhiteSpace(rejected.Reason));
        Assert.Null(await Db.From<TenantEntity>().Where(t => t.TenantName == unknownTenant).SingleOrDefaultAsync(ct));
        Assert.Null(await Schedules.GetAsync(lookup, ct));
    }

    [Fact(DisplayName = "Idempotent re-upsert returns AlreadyInState without bumping version, emitting events, or invalidating plans")]
    public async Task Idempotent_upsert_is_change_gated()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobName = Unique("dyn-idempotent");
        var defId = await RegisterDefAsync(
            jobName,
            ScheduledDelivery.PerOccurrence,
            inputFormat: JobPayloadFormat.Json,
            defaultInput: """{"v":0}"""u8.ToArray(),
            ct: ct
        );
        var tenant = Unique("idem-tenant");
        await Tenants.RegisterAsync(tenant, ct: ct);
        var lookup = new ScheduleLookup(TestNamespace, jobName, "stable-sched");
        var request = new UpsertScheduleRequest(
            Expression: "*/5 * * * *",
            TimeZoneId: "UTC",
            MisfireStrategy: MisfireStrategy.CatchUpOnce,
            MaxOutstanding: 2,
            FullBehavior: ScheduleFullBehavior.Wait,
            TenantName: tenant,
            Input: JobPayload.FromBytes(JobPayloadFormat.Json, """{"k":"v"}"""u8.ToArray()),
            Description: "initial note"
        );

        var created = await Schedules.UpsertAsync(lookup, request, ct);
        Assert.Equal(ControlAction.Applied, created.Action);
        Assert.True(created.Created);
        Assert.Equal(0, created.Version);
        var read = await Schedules.GetAsync(lookup, ct);
        Assert.NotNull(read);

        // Plan an admission while due, then run an identical re-upsert: it must return AlreadyInState, preserve
        // schedule/state versions, emit no extra schedule.upserted event, and leave the in-flight plan valid.
        var now = FloorSeconds(await NowAsync(ct));
        Assert.Equal(
            1,
            await Db.ExecuteRawAsync(
                "UPDATE {schema}.schedules_state SET next_occurrence_at_utc = @p_due, next_evaluation_at_utc = @p_due WHERE schedule_id = @p_id",
                ct,
                ("@p_due", now.AddMinutes(-1)),
                ("@p_id", read.ScheduleId)
            )
        );
        var stateBefore = await Db.From<ScheduleStateEntity>().Where(s => s.Id == read.ScheduleId).SingleOrDefaultAsync(ct);
        var plan = await PlanAsync(now, ct);
        Assert.Single(plan.Groups);

        var repeat = await Schedules.UpsertAsync(lookup, request, ct);
        Assert.Equal(ControlAction.AlreadyInState, repeat.Action);
        Assert.False(repeat.Created);
        Assert.Equal(0, repeat.Version);
        Assert.Equal(1, await CountDefinitionEventsAsync(defId, EventCode.ScheduleUpserted, ct));

        var stateAfter = await Db.From<ScheduleStateEntity>().Where(s => s.Id == read.ScheduleId).SingleOrDefaultAsync(ct);
        Assert.Equal(stateBefore!.Version, stateAfter!.Version);

        // The planned admission still applies because the unchanged upsert did not bump schedule_version.
        var admitted = Assert.Single((await AdmitAsync(plan, ct)).Groups);
        Assert.True(admitted.Applied);

        // Changing a single mutable field applies, bumps version, and emits a second schedule.upserted event.
        var changed = await Schedules.UpsertAsync(lookup, request with { Description = "updated note" }, ct);
        Assert.Equal(ControlAction.Applied, changed.Action);
        Assert.False(changed.Created);
        Assert.Equal(1, changed.Version);
        Assert.Equal(2, await CountDefinitionEventsAsync(defId, EventCode.ScheduleUpserted, ct));
    }

    [Fact(DisplayName = "Re-deploying a retired definition revives and retimes its dynamic schedules without losing config or pause")]
    public async Task Retire_and_redeploy_revives_and_retimes_dynamic_schedules()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobName = Unique("dyn-revive");
        var defaultPayload = """{"v":1}"""u8.ToArray();
        var customPayload = """{"tenant":"acme"}"""u8.ToArray();
        var defId = await RegisterDefAsync(
            jobName,
            ScheduledDelivery.PerOccurrence,
            inputFormat: JobPayloadFormat.Json,
            defaultInput: defaultPayload,
            ct: ct
        );
        var tenant = Unique("revive-tenant");
        await Tenants.RegisterAsync(tenant, ct: ct);

        var activeLookup = new ScheduleLookup(TestNamespace, jobName, "dyn-active");
        var pausedLookup = new ScheduleLookup(TestNamespace, jobName, "dyn-paused");
        Assert.Equal(
            ControlAction.Applied,
            (
                await Schedules.UpsertAsync(
                    activeLookup,
                    new UpsertScheduleRequest(
                        Expression: "*/10 * * * *",
                        TenantName: tenant,
                        Input: JobPayload.FromBytes(JobPayloadFormat.Json, customPayload)
                    ),
                    ct
                )
            ).Action
        );
        Assert.Equal(
            ControlAction.Applied,
            (await Schedules.UpsertAsync(pausedLookup, new UpsertScheduleRequest(Expression: "*/15 * * * *"), ct)).Action
        );
        Assert.Equal(ControlAction.Applied, (await Schedules.PauseAsync(pausedLookup, reasonMessage: "hold", ct: ct)).Action);

        // Retire the definition -> both dynamic schedules become Exhausted with timing_fingerprint = 'retired'.
        Assert.Equal(
            ControlAction.Applied,
            (await Jobs.Definitions.RetireAsync(TestNamespace, jobName, expectedVersion: 0, ct: ct)).Action
        );

        var retiredRows = await Db.From<ScheduleEntity>().Where(s => s.DefinitionId == defId).ToListAsync(ct);
        Assert.Equal(2, retiredRows.Count);
        Assert.All(retiredRows, r => Assert.Equal("retired", r.TimingFingerprint));
        var retiredStates = await Db.From<ScheduleStateEntity>()
            .Where(st => st.NamespaceId == TestNamespaceId && (st.Id == retiredRows[0].Id || st.Id == retiredRows[1].Id))
            .ToListAsync(ct);
        Assert.All(retiredStates, st =>
        {
            Assert.Null(st.NextOccurrenceAtUtc);
            Assert.Null(st.NextEvaluationAtUtc);
            Assert.Equal(ScheduleEvaluationStatus.Exhausted, st.EvaluationStatus);
        });

        // Re-deploy the definition via CatalogRegistrar (with zero declared schedules) -> both dynamic schedules revive
        // and retime from now while preserving expression, tenant, input, and pause state.
        var redeployDef = MakeDef(jobName, ScheduledDelivery.PerOccurrence, JobPayloadFormat.Json, defaultPayload);
        await DeployViaRegistrarAsync([redeployDef], "2.0.0", ct);

        var revivedActive = await Schedules.GetAsync(activeLookup, ct);
        Assert.NotNull(revivedActive);
        Assert.Equal(ScheduleOrigin.Dynamic, revivedActive.Origin);
        Assert.Equal(ScheduleStatus.Active, revivedActive.Status);
        Assert.Equal("*/10 * * * *", revivedActive.Expression);
        Assert.Equal(tenant, revivedActive.TenantName);
        Assert.Equal("""{"tenant":"acme"}""", revivedActive.InputText);
        Assert.NotNull(revivedActive.NextOccurrenceAtUtc);
        var activeState = await Db.From<ScheduleStateEntity>().Where(s => s.Id == revivedActive.ScheduleId).SingleOrDefaultAsync(ct);
        Assert.NotNull(activeState!.NextEvaluationAtUtc);
        Assert.Equal(ScheduleEvaluationStatus.Scheduled, activeState.EvaluationStatus);

        var revivedPaused = await Schedules.GetAsync(pausedLookup, ct);
        Assert.NotNull(revivedPaused);
        Assert.Equal(ScheduleStatus.Paused, revivedPaused.Status);
        Assert.NotNull(revivedPaused.NextOccurrenceAtUtc);
        var pausedState = await Db.From<ScheduleStateEntity>().Where(s => s.Id == revivedPaused.ScheduleId).SingleOrDefaultAsync(ct);
        Assert.Null(pausedState!.NextEvaluationAtUtc);

        var retimedEvents = await Db.From<EventEntity>()
            .Where(e => e.NamespaceId == TestNamespaceId && e.DefinitionId == defId && e.EventCode == EventCode.ScheduleRetimed)
            .ToListAsync(ct);
        Assert.Equal(2, retimedEvents.Count);
        Assert.Equal(["dyn-active", "dyn-paused"], retimedEvents.Select(e => EventDetail(e, "schedule")!).Order().ToArray());
    }

    [Fact(DisplayName = "Re-deploying a retired definition revives a dynamic schedule that runs on a calendar")]
    public async Task Retire_and_redeploy_revives_a_calendar_schedule()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobName = Unique("dyn-cal-revive");
        await RegisterDefAsync(jobName, ScheduledDelivery.PerOccurrence, ct: ct);
        var calendar = new CalendarLookup(TestNamespace, Unique("revive-cal"));
        var draft = await Calendars.SaveDraftAsync(
            calendar,
            CalendarRole.Occurrence,
            """{"kind":"daily-local-time","timeZone":"UTC","times":["09:00"]}""",
            ct: ct
        );
        Assert.Equal(ControlAction.Applied, (await Calendars.PublishAsync(calendar, draft.Version!.Value, ct: ct)).Action);
        var lookup = new ScheduleLookup(TestNamespace, jobName, "on-calendar");
        Assert.Equal(
            ControlAction.Applied,
            (await Schedules.UpsertAsync(lookup, new UpsertScheduleRequest(Calendar: calendar.CalendarName), ct)).Action
        );
        Assert.Equal(
            ControlAction.Applied,
            (await Jobs.Definitions.RetireAsync(TestNamespace, jobName, expectedVersion: 0, ct: ct)).Action
        );

        // The deploy declares no calendar, so the one the retired schedule names is read for its revival alone.
        await DeployViaRegistrarAsync([MakeDef(jobName, ScheduledDelivery.PerOccurrence)], "2.0.0", ct);

        var revived = await Schedules.GetAsync(lookup, ct);
        Assert.NotNull(revived);
        Assert.Equal(ScheduleStatus.Active, revived.Status);
        Assert.NotNull(revived.NextOccurrenceAtUtc);
    }

    [Fact(
        DisplayName = "Deploying a Permanent definition with only dynamic schedules refreshes its Idle slot without altering dynamic rows"
    )]
    public async Task Permanent_definition_with_only_dynamic_schedules_refreshes_slot_on_redeploy()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobName = Unique("dyn-perm-refresh");
        var v1Input = """{"v":1}"""u8.ToArray();
        var v2Input = """{"v":2}"""u8.ToArray();
        var defV1 = MakeDef(jobName, ScheduledDelivery.Permanent, JobPayloadFormat.Json, v1Input) with
        {
            Priority = JobPriority.Normal,
            EventRecording = EventRecording.Failures,
        };
        await DeployViaRegistrarAsync([defV1], "1.0.0", ct);

        var lookup = new ScheduleLookup(TestNamespace, jobName, "only-dynamic");
        Assert.Equal(
            ControlAction.Applied,
            (await Schedules.UpsertAsync(lookup, new UpsertScheduleRequest(Expression: "*/10 * * * *"), ct)).Action
        );
        var dynBefore = await Schedules.GetAsync(lookup, ct);
        var slotId = await ScheduleTestOps.SlotIdAsync(Db, TestNamespace, jobName, ct);

        // Redeploy v2 with updated default input, priority, and event recording, still declaring zero code schedules.
        var defV2 = MakeDef(jobName, ScheduledDelivery.Permanent, JobPayloadFormat.Json, v2Input) with
        {
            Priority = JobPriority.High,
            EventRecording = EventRecording.Audit,
        };
        await DeployViaRegistrarAsync([defV2], "2.0.0", ct);

        var slotJob = await Db.From<JobEntity>().Where(j => j.Id == slotId).SingleOrDefaultAsync(ct);
        var slotState = await Db.From<JobStateEntity>().Where(r => r.Id == slotId).SingleOrDefaultAsync(ct);
        Assert.Equal("""{"v":2}""", Encoding.UTF8.GetString(slotJob!.Input!));
        Assert.Equal(EventRecording.Audit, slotJob.EventRecording);
        Assert.Equal(JobPriority.High, slotState!.Priority);

        // The dynamic schedule itself stayed intact and untouched (same version, still Active).
        var dynAfter = await Schedules.GetAsync(lookup, ct);
        Assert.NotNull(dynAfter);
        Assert.Equal(ScheduleOrigin.Dynamic, dynAfter.Origin);
        Assert.Equal(ScheduleStatus.Active, dynAfter.Status);
        Assert.Equal(dynBefore!.Version, dynAfter.Version);
    }

    [Theory(
        DisplayName = "Reassigning a tenant-parked dynamic schedule to an Active tenant or null without retiming restores its due cursor"
    )]
    [InlineData(ScheduleEvaluationStatus.Scheduled, false)]
    [InlineData(ScheduleEvaluationStatus.WaitingForCapacity, false)]
    [InlineData(ScheduleEvaluationStatus.JobUnavailable, false)]
    [InlineData(ScheduleEvaluationStatus.Resumed, false)]
    [InlineData(ScheduleEvaluationStatus.Exhausted, true)]
    public async Task Upsert_reassigning_tenant_parked_schedule_restores_due_cursor(ScheduleEvaluationStatus status, bool pausedWithEnd)
    {
        var ct = TestContext.Current.CancellationToken;
        var jobName = Unique("dyn-unpark-tenant");
        await RegisterDefAsync(jobName, ScheduledDelivery.PerOccurrence, ct: ct);
        var t1 = Unique("tenant-parked-a");
        var t2 = Unique("tenant-parked-b");
        await Tenants.RegisterAsync(t1, ct: ct);
        await Tenants.RegisterAsync(t2, ct: ct);
        var lookup = new ScheduleLookup(TestNamespace, jobName, "reassigned");
        var request = new UpsertScheduleRequest(Expression: "*/5 * * * *", TenantName: t1);
        Assert.Equal(ControlAction.Applied, (await Schedules.UpsertAsync(lookup, request, ct)).Action);
        var scheduleId = (await Schedules.GetAsync(lookup, ct))!.ScheduleId;

        // The schedule as the suspension finds it: in the given evaluation status, active or paused with an end.
        DateTime? pausedUntil = pausedWithEnd ? FloorSeconds((await NowAsync(ct)).AddHours(2)) : null;
        if (pausedWithEnd)
        {
            Assert.Equal(ControlAction.Applied, (await Schedules.PauseAsync(lookup, untilUtc: pausedUntil, ct: ct)).Action);
        }

        await Db.From<ScheduleStateEntity>()
            .Where(s => s.Id == scheduleId)
            .UpdateOnlyAsync(() => new ScheduleStateEntity { EvaluationStatus = status }, ct);
        foreach (var (parkedUnder, reassignedTo) in new[] { (t1, t2), (t2, (string?)null) })
        {
            // A suspension takes the schedule out of the due index (next_evaluation_at_utc = NULL) as it is.
            Assert.Equal(ControlAction.Applied, (await Tenants.SuspendAsync(parkedUnder, ct: ct)).Action);
            var parked = await Db.From<ScheduleStateEntity>().Where(s => s.Id == scheduleId).SingleOrDefaultAsync(ct);
            Assert.Equal((null, status), (parked!.NextEvaluationAtUtc, parked.EvaluationStatus));

            // The same timing (retime = false) under an Active tenant, then under none.
            var reassigned = await Schedules.UpsertAsync(lookup, request with { TenantName = reassignedTo }, ct);

            // Due as the tenant's resume would leave it: a paused schedule at its pause end, a Scheduled one at its
            // next occurrence, any other at once.
            Assert.Equal(ControlAction.Applied, reassigned.Action);
            var restored = await Db.From<ScheduleStateEntity>().Where(s => s.Id == scheduleId).SingleOrDefaultAsync(ct);
            Assert.NotNull(restored!.NextEvaluationAtUtc);
            var due =
                pausedWithEnd ? pausedUntil
                : status == ScheduleEvaluationStatus.Scheduled ? restored.NextOccurrenceAtUtc
                : restored.ModifiedAtUtc;
            Assert.Equal((due, status), (restored.NextEvaluationAtUtc, restored.EvaluationStatus));
        }
    }

    [Fact(DisplayName = "An interval schedule keeps its anchor when it is upserted again, unchanged or with a new interval")]
    public async Task An_interval_schedule_keeps_its_anchor_across_upserts()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobName = Unique("dyn-anchor");
        var defId = await RegisterDefAsync(jobName, ScheduledDelivery.PerOccurrence, ct: ct);
        var lookup = new ScheduleLookup(TestNamespace, jobName, "every-five");

        Assert.Equal(ControlAction.Applied, (await Schedules.UpsertAsync(lookup, new UpsertScheduleRequest(Expression: "5m"), ct)).Action);
        var anchor = (await ReadScheduleAsync(defId, "every-five", ct)).IntervalAnchorAtUtc;
        Assert.NotNull(anchor);

        // The same request again is no change: the anchor it would stamp is the one already stored.
        Assert.Equal(
            ControlAction.AlreadyInState,
            (await Schedules.UpsertAsync(lookup, new UpsertScheduleRequest(Expression: "5m"), ct)).Action
        );
        Assert.Equal(0, await CountDefinitionEventsAsync(defId, EventCode.ScheduleRetimed, ct));

        // A new interval retimes on the same anchor, so the cadence keeps its phase.
        var widened = await Schedules.UpsertAsync(lookup, new UpsertScheduleRequest(Expression: "10m"), ct);
        Assert.Equal(ControlAction.Applied, widened.Action);
        Assert.Equal(anchor, (await ReadScheduleAsync(defId, "every-five", ct)).IntervalAnchorAtUtc);
        Assert.Equal(1, await CountDefinitionEventsAsync(defId, EventCode.ScheduleRetimed, ct));
        Assert.Equal(0, (widened.NextOccurrenceAtUtc!.Value - anchor.Value).Ticks % TimeSpan.FromMinutes(10).Ticks);
    }

    [Fact(DisplayName = "A dynamic schedule's start and end bounds are stored, and its first occurrence waits for the start")]
    public async Task A_bounded_dynamic_schedule_stores_its_bounds_and_starts_at_its_start()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobName = Unique("dyn-bounded");
        var defId = await RegisterDefAsync(jobName, ScheduledDelivery.PerOccurrence, ct: ct);
        var start = FloorSeconds(await NowAsync(ct)).AddDays(2);
        var end = start.AddDays(1);

        var created = await Schedules.UpsertAsync(
            new ScheduleLookup(TestNamespace, jobName, "window"),
            new UpsertScheduleRequest(Expression: "*/5 * * * *", StartAtUtc: start, EndBeforeUtc: end),
            ct
        );

        Assert.Equal(ControlAction.Applied, created.Action);
        var stored = await ReadScheduleAsync(defId, "window", ct);
        Assert.Equal(start, stored.StartAtUtc);
        Assert.Equal(end, stored.EndBeforeUtc);
        Assert.InRange(created.NextOccurrenceAtUtc!.Value, start, start.AddMinutes(5));
    }

    private static void AssertRejected(UpsertScheduleResponse response, string reason)
    {
        Assert.Equal(ControlAction.Rejected, response.Action);
        Assert.Equal(reason, response.Reason);
    }

    private async Task<ScheduleEntity> ReadScheduleAsync(int defId, string scheduleName, CancellationToken ct) =>
        (await Db.From<ScheduleEntity>().Where(s => s.DefinitionId == defId && s.ScheduleName == scheduleName).SingleOrDefaultAsync(ct))!;

    private async Task DeployViaRegistrarAsync(IReadOnlyList<JobDescriptor> defs, string version, CancellationToken ct)
    {
        var registrar = new CatalogRegistrar(
            Services.GetRequiredService<DefinitionsOperations>(),
            Services.GetRequiredService<SchedulesOperations>(),
            Services.GetRequiredService<IJobPayloadSerializerRegistry>(),
            Services.GetRequiredService<IOptions<JobsOptions>>(),
            Services.GetRequiredService<CalendarsOperations>()
        );
        var registration = new WorkerRegistration(TestNamespace, null, null, new JobDescriptorManifest(TestNamespace, [.. defs]), []);
        var now = await NowAsync(ct);
        await Db.RunInTransactionAsync(
            async (tx, token) =>
            {
                await registrar.RegisterAsync(registration, TestNamespaceId, [.. defs], version, now, tx, token);
                return true;
            },
            commit: static _ => true,
            ct
        );
    }

    private async Task<DateTime> NowAsync(CancellationToken ct) => await Services.GetRequiredService<IActaClock>().GetUtcNowAsync(ct);

    private static DateTime FloorSeconds(DateTime t) => new(t.Ticks - t.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);

    private async Task<AdmitScheduleFiringsCommand> PlanAsync(DateTime nowUtc, CancellationToken ct)
    {
        var due = await Services
            .GetRequiredService<ListDueSchedulesHandler>()
            .HandleAsync(new ListDueSchedulesQuery(TestNamespaceId, nowUtc, 100), ct);
        var resolve = await Services
            .GetRequiredService<CalendarsOperations>()
            .PreloadAsync(TestNamespaceId, due.Schedules.SelectMany(s => s.Timing().CalendarNames()), ct);
        return ScheduleAdmitter.Plan(TestNamespaceId, due.Schedules, nowUtc, resolve);
    }

    private Task<AdmitScheduleFiringsResponse> AdmitAsync(AdmitScheduleFiringsCommand plan, CancellationToken ct) =>
        Services.GetRequiredService<AdmitScheduleFiringsHandler>().HandleAsync(plan, ct);

    private async Task<int> CountDefinitionEventsAsync(int defId, EventCode code, CancellationToken ct) =>
        (
            await Db.From<EventEntity>()
                .Where(e => e.NamespaceId == TestNamespaceId && e.DefinitionId == defId && e.EventCode == code)
                .ToListAsync(ct)
        ).Count;

    private async Task<int> RegisterDefAsync(
        string jobName,
        ScheduledDelivery delivery,
        JobPayloadFormat? inputFormat = null,
        byte[]? defaultInput = null,
        TenantRequirement tenantRequirement = TenantRequirement.Optional,
        int? deadlineSeconds = null,
        string? lane = null,
        CancellationToken ct = default
    )
    {
        var def = MakeDef(jobName, delivery, inputFormat, defaultInput, tenantRequirement, deadlineSeconds, lane);
        var map = await DefinitionTestOps.RegisterAsync(Services, TestNamespaceId, [def], ct);
        return map[jobName];
    }

    private static JobDescriptor MakeDef(
        string jobName,
        ScheduledDelivery delivery,
        JobPayloadFormat? inputFormat = null,
        byte[]? defaultInput = null,
        TenantRequirement tenantRequirement = TenantRequirement.Optional,
        int? deadlineSeconds = null,
        string? lane = null
    )
    {
        var fmt = inputFormat ?? JobPayloadFormat.None;
        return new JobDescriptor(
            JobName: jobName,
            HandlerType: typeof(object),
            MethodName: "M",
            InputType: fmt == JobPayloadFormat.None ? typeof(void) : typeof(object),
            ResultType: null,
            InputPayloadFormat: fmt,
            ResultPayloadFormat: null,
            Priority: JobPriority.Normal,
            MaxAttempts: 1,
            EventRecording: EventRecording.Audit,
            AlertProfile: AlertProfile.None,
            FiringFailurePolicy: FiringFailurePolicy.Continue,
            ScheduledDelivery: delivery,
            Invoker: null!,
            DeserializeInput: null!,
            SerializeResult: null
        )
        {
            TenantRequirement = tenantRequirement,
            DeadlineSeconds = deadlineSeconds,
            Lane = lane,
            CreateDefaultInput = defaultInput is null ? null : () => defaultInput,
            SerializeInput = defaultInput is null ? null : (_, obj) => JobPayload.FromBytes(JobPayloadFormat.Json, (byte[])obj),
        };
    }
}
