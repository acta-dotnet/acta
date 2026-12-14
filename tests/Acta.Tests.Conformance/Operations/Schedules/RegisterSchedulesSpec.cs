using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Schedules;

/// <summary>
/// A deploy's re-registration against a slot a host is already executing: every deploy re-registers
/// every declared slot, so the upsert has to re-assert the declaration without
/// disturbing a row that carries a live execution lease.
/// </summary>
[ConformanceSpec(
    "schedule.slot-re-registration",
    "A deploy does not disturb a slot a running host is executing",
    Area = "Scheduling",
    Contract = "Registration never moves a slot, writes a cursor only on a retime or where the stored one was cleared, and never adopts an ordinary job."
)]
[Deploys("add-numbers")]
public sealed class RegisterSchedulesSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<RegisterSchedulesSpec>>
{
    // Live slot cursors are this spec's subject; the harness default would park them.
    protected override bool ParkScheduleSlots => false;

    private const string Cron5 = "*/5 * * * *";

    private int TestNamespaceId => Runtime.RegisteredNamespaceIds[TestNamespace];

    private static DateTime FloorSeconds(DateTime t) => new(t.Ticks - (t.Ticks % TimeSpan.TicksPerSecond), t.Kind);

    [Fact(DisplayName = "Re-registering a slot that is executing leaves its status, lease, and cursor to the running execution")]
    public async Task Re_registering_an_in_flight_slot_leaves_it_to_the_running_execution()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobName = $"reregister-inflight-{Guid.NewGuid():N}";
        var firstCursor = FloorSeconds(DateTime.UtcNow.AddHours(6));
        var secondCursor = FloorSeconds(DateTime.UtcNow.AddHours(9));

        var defId = await CreateDefinitionAsync(jobName, ct);
        await RegisterAsync(defId, jobName, [Slot("only", firstCursor)], ct);

        var slotId = await SlotIdAsync(jobName, ct);
        await LeaseInFlightAsync(Db, slotId, DateTime.UtcNow.AddMinutes(5), ct);

        // A later deploy's reconcile: same definition, a changed timing with its first occurrence.
        await RegisterAsync(defId, jobName, [Slot("only", secondCursor) with { Expression = "*/10 * * * *" }], ct);

        var slot = await ReadJobAsync(slotId, ct);
        Assert.Equal(JobStatusCode.Executing, slot.Status);

        // The lease has to survive: the heartbeat treats its returned id set as authoritative and
        // cancels any running attempt missing from it, so clearing the lease here strands the body.
        var runtime = Assert.Single(await Db.From<JobStateEntity>().Where(r => r.Id == slotId).ToListAsync(ct));
        Assert.NotNull(runtime.LeasedByWorkerId);
        Assert.Equal(JobStatusCode.Executing, runtime.Status);

        // The retime still lands, on the row that carries it: admission reads the cursor from the schedule, so
        // skipping the slot does not lose the new cadence.
        var schedule = Assert.Single(await ScheduleTestOps.ReadAsync(Db, slotId, ct), s => s.ScheduleName == "only");
        Assert.Equal(secondCursor, schedule.NextOccurrenceAtUtc);
    }

    [Fact(DisplayName = "Re-registering an Idle slot leaves it Idle, keeps its cursor under an unchanged timing, and lands a retime's")]
    public async Task Re_registering_an_idle_slot_lands_the_declaration_on_the_schedule()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobName = $"reregister-idle-{Guid.NewGuid():N}";
        var firstCursor = FloorSeconds(DateTime.UtcNow.AddHours(6));
        var secondCursor = FloorSeconds(DateTime.UtcNow.AddHours(9));

        var defId = await CreateDefinitionAsync(jobName, ct);
        await RegisterAsync(defId, jobName, [Slot("only", firstCursor)], ct);
        var slotId = await SlotIdAsync(jobName, ct);

        // Another cursor under the same timing is a plan that copied a stale read: the stored cursor stands.
        await RegisterAsync(defId, jobName, [Slot("only", secondCursor)], ct);
        Assert.Equal(firstCursor, Assert.Single(await ScheduleTestOps.ReadAsync(Db, slotId, ct)).NextOccurrenceAtUtc);

        await RegisterAsync(defId, jobName, [Slot("only", secondCursor) with { Expression = "*/10 * * * *" }], ct);

        var slot = await ReadJobAsync(slotId, ct);
        Assert.Equal(JobStatusCode.Idle, slot.Status);
        Assert.Null(slot.NextRunAtUtc);
        Assert.Equal(secondCursor, Assert.Single(await ScheduleTestOps.ReadAsync(Db, slotId, ct)).NextOccurrenceAtUtc);
    }

    [Fact(DisplayName = "Re-registering an unchanged declaration writes nothing: no version moves on the slot or its schedule")]
    public async Task Re_registering_an_unchanged_declaration_writes_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobName = $"reregister-same-{Guid.NewGuid():N}";
        var cursor = FloorSeconds(DateTime.UtcNow.AddHours(6));

        var defId = await CreateDefinitionAsync(jobName, ct);
        await RegisterAsync(defId, jobName, [Slot("only", cursor)], ct);
        var slotId = await SlotIdAsync(jobName, ct);
        var slotBefore = Assert.Single(await Db.From<JobStateEntity>().Where(r => r.Id == slotId).ToListAsync(ct));
        var scheduleBefore = Assert.Single(await ScheduleTestOps.ReadAsync(Db, slotId, ct));

        // The restart of an unchanged build: same expression, same cursor.
        await RegisterAsync(defId, jobName, [Slot("only", cursor)], ct);

        var slotAfter = Assert.Single(await Db.From<JobStateEntity>().Where(r => r.Id == slotId).ToListAsync(ct));
        var scheduleAfter = Assert.Single(await ScheduleTestOps.ReadAsync(Db, slotId, ct));
        Assert.Equal(slotBefore.Version, slotAfter.Version);
        Assert.Equal(slotBefore.ModifiedAtUtc, slotAfter.ModifiedAtUtc);
        Assert.Equal(scheduleBefore.Version, scheduleAfter.Version);
        Assert.Equal(scheduleBefore.Config.ModifiedAtUtc, scheduleAfter.Config.ModifiedAtUtc);
        Assert.Equal(scheduleBefore.Cursor.ModifiedAtUtc, scheduleAfter.Cursor.ModifiedAtUtc);
    }

    [Fact(DisplayName = "Re-registering a finished slot leaves it finished: only an operator's restart brings it back")]
    public async Task Re_registering_a_finished_slot_leaves_it_finished()
    {
        var ct = TestContext.Current.CancellationToken;
        var cursor = FloorSeconds(DateTime.UtcNow.AddHours(6));

        foreach (var finished in new[] { JobStatusCode.Succeeded, JobStatusCode.Failed, JobStatusCode.Cancelled })
        {
            var jobName = $"reregister-finished-{Guid.NewGuid():N}";
            var defId = await CreateDefinitionAsync(jobName, ct);
            await RegisterAsync(defId, jobName, [Slot("only", cursor)], ct);
            var slotId = await SlotIdAsync(jobName, ct);
            await Db.ExecuteRawAsync(
                "UPDATE {schema}.jobs_state SET job_status_code = @p_status, next_run_at_utc = NULL WHERE job_id = @p_id",
                ct,
                ("@p_status", (byte)finished),
                ("@p_id", slotId)
            );

            await RegisterAsync(defId, jobName, [Slot("only", cursor)], ct);

            var slot = await ReadJobAsync(slotId, ct);
            Assert.Equal(finished, slot.Status);
            Assert.Null(slot.NextRunAtUtc);
        }
    }

    [Fact(DisplayName = "An ordinary job keyed by the job name and the slot coexist: registration adopts nothing")]
    public async Task Registration_adopts_no_ordinary_job_keyed_by_the_job_name()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobName = $"reregister-taken-{Guid.NewGuid():N}";
        var cursor = FloorSeconds(DateTime.UtcNow.AddHours(6));
        var defId = await CreateDefinitionAsync(jobName, ct);

        // An ordinary job keyed by the job name, before any schedule was declared: unrelated to the slot.
        var ordinary = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, jobName, JobPayload.Json(1), IdempotencyKey: jobName),
            ct
        );
        var before = await ReadJobAsync(ordinary.JobId, ct);

        var slots = await RegisterAsync(defId, jobName, [Slot("only", cursor)], ct);

        Assert.NotEqual(ordinary.JobId, slots[defId]);
        var after = await ReadJobAsync(ordinary.JobId, ct);
        Assert.Equal(before.Status, after.Status);
        Assert.Equal(before.NextRunAtUtc, after.NextRunAtUtc);
        Assert.Equal(before.JobState.Version, after.JobState.Version);
        Assert.Empty(await Db.From<ScheduleEntity>().Where(s => s.JobId == ordinary.JobId).ToListAsync(ct));
    }

    [Fact(
        DisplayName = "A deploy leaves a slot parked part-way through an occurrence where it waits: Suspended, or Ready at its wake instant"
    )]
    public async Task A_deploy_leaves_a_parked_slot_where_it_waits()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = FloorSeconds(DateTime.UtcNow);
        var due = now.AddMinutes(-10);
        var wake = now.AddMinutes(10);

        foreach (var suspended in new[] { false, true })
        {
            // The occurrence due ten minutes ago began, then re-armed at a wake instant or parked on a wait;
            // a re-arm never advances its cursor.
            var jobName = $"reregister-parked-{Guid.NewGuid():N}";
            var defId = await CreateDefinitionAsync(jobName, ct);
            await RegisterAsync(defId, jobName, [Slot("only", due)], ct);
            var slotId = await SlotIdAsync(jobName, ct);
            await SetRuntimeAsync(slotId, suspended ? JobStatusCode.Suspended : JobStatusCode.Ready, suspended ? null : wake, ct);

            await PlanAndRegisterAsync(defId, jobName, Cron5, description: null, now, ct);

            var slot = await ReadJobAsync(slotId, ct);
            Assert.Equal(suspended ? JobStatusCode.Suspended : JobStatusCode.Ready, slot.Status);
            Assert.Equal(suspended ? null : wake, slot.NextRunAtUtc);
            var schedule = Assert.Single(await ScheduleTestOps.ReadAsync(Db, slotId, ct));
            Assert.Equal(due, schedule.NextOccurrenceAtUtc);
        }
    }

    [Fact(DisplayName = "A deploy leaves an attempt in flight its due cursor, so a reclaim or re-arm of it still sees its occurrence")]
    public async Task A_deploy_leaves_an_attempt_in_flight_its_due_cursor()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = FloorSeconds(DateTime.UtcNow);
        var due = now.AddMinutes(-10);
        var jobName = $"reregister-inflight-due-{Guid.NewGuid():N}";
        var defId = await CreateDefinitionAsync(jobName, ct);
        await RegisterAsync(defId, jobName, [Slot("only", due)], ct);
        var slotId = await SlotIdAsync(jobName, ct);
        await LeaseInFlightAsync(Db, slotId, DateTime.UtcNow.AddMinutes(5), ct);

        await PlanAndRegisterAsync(defId, jobName, Cron5, description: null, now, ct);

        var schedule = Assert.Single(await ScheduleTestOps.ReadAsync(Db, slotId, ct));
        Assert.Equal(due, schedule.NextOccurrenceAtUtc);
    }

    [Fact(
        DisplayName = "A deploy that changes a schedule's timing reseeds its cursor after now and audits the retime; an edit of its text does not"
    )]
    public async Task A_deploy_that_changes_the_timing_retimes_the_schedule()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = FloorSeconds(DateTime.UtcNow);
        var due = now.AddMinutes(-10);
        var jobName = $"reregister-retime-{Guid.NewGuid():N}";
        var defId = await CreateDefinitionAsync(jobName, ct);
        await RegisterAsync(defId, jobName, [Slot("only", due)], ct);
        var slotId = await SlotIdAsync(jobName, ct);

        // The old timing's undecided occurrence is discarded: the cursor moves to the new timing's first occurrence
        // after now.
        await PlanAndRegisterAsync(defId, jobName, "*/7 * * * *", description: null, now, ct);

        var retimed = Assert.Single(await ScheduleTestOps.ReadAsync(Db, slotId, ct));
        Assert.True(retimed.NextOccurrenceAtUtc > now, $"cursor {retimed.NextOccurrenceAtUtc:O} must move past now");
        Assert.Equal(1, await CountEventsAsync(slotId, EventCode.ScheduleRetimed, ct));

        await PlanAndRegisterAsync(defId, jobName, "*/7 * * * *", description: "edited", now, ct);

        var edited = Assert.Single(await ScheduleTestOps.ReadAsync(Db, slotId, ct));
        Assert.Equal(retimed.NextOccurrenceAtUtc, edited.NextOccurrenceAtUtc);
        Assert.Equal("edited", edited.Description);
        Assert.Equal(1, await CountEventsAsync(slotId, EventCode.ScheduleRetimed, ct));
    }

    [Fact(
        DisplayName = "A deploy that drops a schedule records schedule.orphaned, and one that brings it back schedule.retimed, below Audit too"
    )]
    public async Task A_deploy_records_a_schedule_it_drops_and_one_it_brings_back()
    {
        var ct = TestContext.Current.CancellationToken;
        var cursor = FloorSeconds(DateTime.UtcNow).AddHours(6);
        var jobName = $"reregister-orphan-{Guid.NewGuid():N}";
        var defId = await CreateDefinitionAsync(jobName, ct, EventRecordingCode.Failures);
        await RegisterAsync(defId, jobName, [Slot("kept", cursor), Slot("dropped", cursor)], ct);
        var slotId = await SlotIdAsync(jobName, ct);

        await RegisterAsync(defId, jobName, [Slot("kept", cursor)], ct);
        await RegisterAsync(defId, jobName, [Slot("kept", cursor)], ct);

        // Dropped once, recorded once: the second deploy finds it already orphaned.
        Assert.Equal("dropped", EventDetail(await ReadSingleEventAsync(slotId, EventCode.ScheduleOrphaned, ct), "schedule"));
        Assert.Equal(0, await CountEventsAsync(slotId, EventCode.ScheduleRetimed, ct));

        await RegisterAsync(defId, jobName, [Slot("kept", cursor), Slot("dropped", cursor)], ct);

        // Back with the timing it had: its cursor starts over, which is a retime.
        Assert.Equal("dropped", EventDetail(await ReadSingleEventAsync(slotId, EventCode.ScheduleRetimed, ct), "schedule"));
        var schedules = await Db.From<ScheduleEntity>().Where(s => s.JobId == slotId).ToListAsync(ct);
        Assert.Equal(ScheduleStatusCode.Active, Assert.Single(schedules, s => s.ScheduleName == "dropped").Status);
    }

    [Fact(DisplayName = "A slot input with a format and no bytes registers and re-registers as a zero-length input, not NULL")]
    public async Task A_slot_input_with_a_format_and_no_bytes_registers_as_a_zero_length_input()
    {
        var ct = TestContext.Current.CancellationToken;
        var cursor = FloorSeconds(DateTime.UtcNow.AddHours(6));
        var serializer = Services.GetRequiredService<IJobPayloadSerializerRegistry>().Resolve(JobPayloadFormat.Bytes.Id);

        // The default input of a handler that takes ReadOnlyMemory<byte>, and a custom format whose encoding is empty.
        JobPayload[] inputs =
        [
            serializer.Serialize(default(ReadOnlyMemory<byte>)),
            JobPayload.FromBytes(JobPayloadFormat.Custom(200, "empty-custom"), []),
        ];
        foreach (var input in inputs)
        {
            var jobName = $"register-empty-input-{Guid.NewGuid():N}";
            var defId = await CreateDefinitionAsync(jobName, ct);
            var definition = new DefinitionSchedules(
                NamespaceId: TestNamespaceId,
                DefinitionId: defId,
                InputFormatId: input.Format.Id,
                Input: input.Data,
                ScheduledDelivery: ScheduledDeliveryCode.Permanent,
                Schedules: [Slot("only", cursor)]
            );

            // The first deploy inserts the slot and every later deploy updates it in place.
            await ScheduleTestOps.RegisterAsync(Services, [definition], ct);
            await ScheduleTestOps.RegisterAsync(Services, [definition], ct);

            var slotId = await SlotIdAsync(jobName, ct);
            var slot = await Db.From<JobEntity>().Where(j => j.Id == slotId).SingleOrDefaultAsync(ct);
            Assert.NotNull(slot);
            Assert.Equal(input.Format.Id, slot.InputFormatId);
            Assert.NotNull(slot.Input);
            Assert.Empty(slot.Input);
        }
    }

    [Fact(DisplayName = "A deploy waits for a slot's state row before it locks the slot's jobs row")]
    public async Task A_deploy_takes_a_slots_state_row_before_its_jobs_row()
    {
        if (Db.Provider == DbProvider.Sqlite)
        {
            Assert.Skip("SQLite has one writer: a deploy never holds one row while it waits for another.");
        }
        var ct = TestContext.Current.CancellationToken;
        var cursor = FloorSeconds(DateTime.UtcNow.AddHours(6));
        var jobName = Unique("register-lock-order");
        var defId = await CreateDefinitionAsync(jobName, ct);
        await RegisterAsync(defId, jobName, [Slot("only", cursor)], ct);
        var slotId = await SlotIdAsync(jobName, ct);

        // A handler that starts a child holds the slot's state row and then asks for its jobs row.
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var holder = await connection.BeginTransactionAsync(ct);
        await JobRowLock.TakeAsync(Db, holder, "jobs_state", slotId, noWait: false, ct);

        var deploy = RegisterAsync(defId, jobName, [Slot("only", cursor)], ct);
        // SQL Server's probe reads the whole batch's text, PostgreSQL's the waiting statement's, which names its lock.
        var waiting = Db.Provider == DbProvider.SqlServer ? "@input_changed" : "register_schedules_lock";
        await LockWaitProbe.WaitAsync(Db, waiting, LockWait.Row, deploy, holder, ct);
        await using (var other = await Db.OpenConnectionAsync(ct))
        await using (var free = await other.BeginTransactionAsync(ct))
        {
            await JobRowLock.TakeAsync(Db, free, "jobs", slotId, noWait: true, ct);
        }

        await holder.CommitAsync(ct);
        await deploy;
    }

    [Fact(DisplayName = "A deploy that changes a permanent job's input moves its version, and one that keeps it does not")]
    public async Task A_deploy_that_changes_the_slot_input_moves_its_version()
    {
        var ct = TestContext.Current.CancellationToken;
        var cursor = FloorSeconds(DateTime.UtcNow.AddHours(6));
        var jobName = Unique("register-input-version");
        var defId = await CreateDefinitionAsync(jobName, ct);
        DefinitionSchedules Deploy(string json) =>
            new(
                NamespaceId: TestNamespaceId,
                DefinitionId: defId,
                InputFormatId: JobPayloadFormat.Json.Id,
                Input: System.Text.Encoding.UTF8.GetBytes(json),
                ScheduledDelivery: ScheduledDeliveryCode.Permanent,
                Schedules: [Slot("only", cursor)]
            );

        await ScheduleTestOps.RegisterAsync(Services, [Deploy("""{"a":1}""")], ct);
        var slot = JobLookup.ById(await SlotIdAsync(jobName, ct));
        var first = (await Jobs.GetAsync(slot, ct))!.Version;

        // An input update checked against the version it read must not overwrite a deploy's input unseen.
        await ScheduleTestOps.RegisterAsync(Services, [Deploy("""{"a":1}""")], ct);
        Assert.Equal(first, (await Jobs.GetAsync(slot, ct))!.Version);
        await ScheduleTestOps.RegisterAsync(Services, [Deploy("""{"a":2}""")], ct);
        Assert.Equal(first + 1, (await Jobs.GetAsync(slot, ct))!.Version);
    }

    /// <summary>Puts the slot in flight with a lease, as a claim on another host would leave it.</summary>
    private static Task LeaseInFlightAsync(IDbSession db, long jobId, DateTime leaseExpiresAtUtc, CancellationToken ct) =>
        db.ExecuteRawAsync(
            "UPDATE {schema}.jobs_state SET job_status_code = @p_status, leased_by_worker_id = @p_worker, "
                + "lease_expires_at_utc = @p_expires WHERE job_id = @p_id",
            ct,
            ("@p_status", (byte)JobStatusCode.Executing),
            ("@p_worker", 1),
            ("@p_expires", leaseExpiresAtUtc),
            ("@p_id", jobId)
        );

    private async Task<int> CreateDefinitionAsync(
        string jobName,
        CancellationToken ct,
        EventRecordingCode recording = EventRecordingCode.Audit
    )
    {
        var map = await DefinitionTestOps.RegisterAsync(Services, TestNamespaceId, [Def(jobName) with { EventRecording = recording }], ct);
        return map[jobName];
    }

    private async Task<IReadOnlyDictionary<int, long>> RegisterAsync(
        int defId,
        string jobName,
        IReadOnlyList<SlotSchedule> schedules,
        CancellationToken ct
    )
    {
        var definition = new DefinitionSchedules(
            NamespaceId: TestNamespaceId,
            DefinitionId: defId,
            InputFormatId: 0,
            Input: ReadOnlyMemory<byte>.Empty,
            ScheduledDelivery: ScheduledDeliveryCode.Permanent,
            Schedules: schedules
        );
        return await ScheduleTestOps.RegisterAsync(Services, [definition], ct);
    }

    /// <summary>A deploy's registration of one declared schedule: read stored state, plan, register.</summary>
    private async Task PlanAndRegisterAsync(
        int defId,
        string jobName,
        string expression,
        string? description,
        DateTime nowUtc,
        CancellationToken ct
    )
    {
        var stored = (
            await Services.GetRequiredService<ListScheduleStatesHandler>().HandleAsync(new ListScheduleStatesQuery(TestNamespaceId), ct)
        ).States;
        var storedForDef = stored.Where(s => s.DefinitionId == defId).ToDictionary(s => s.ScheduleName, s => s, StringComparer.Ordinal);
        var declared = new[]
        {
            new ScheduleDescriptor(
                jobName,
                "only",
                expression,
                null,
                MisfireStrategyCode.Skip,
                ScheduleExpressionKindCode.Cron,
                description,
                []
            ),
        };
        await RegisterAsync(
            defId,
            jobName,
            ScheduleRegistrationPlan.Plan(declared, storedForDef, nowUtc, t => new ScheduleSource(t, null, null)),
            ct
        );
    }

    private Task SetRuntimeAsync(long slotId, JobStatusCode status, DateTime? nextRunAtUtc, CancellationToken ct) =>
        Db.ExecuteRawAsync(
            "UPDATE {schema}.jobs_state SET job_status_code = @p_status, next_run_at_utc = @p_next WHERE job_id = @p_id",
            ct,
            ("@p_status", (byte)status),
            ("@p_next", nextRunAtUtc),
            ("@p_id", slotId)
        );

    private Task<long> SlotIdAsync(string jobName, CancellationToken ct) => ScheduleTestOps.SlotIdAsync(Db, TestNamespace, jobName, ct);

    private static SlotSchedule Slot(string name, DateTime cursor, MisfireStrategyCode misfire = MisfireStrategyCode.Skip) =>
        new(name, Cron5, null, misfire, ScheduleExpressionKindCode.Cron, null, cursor);

    private static JobDescriptor Def(string name) =>
        new(
            JobName: name,
            HandlerType: typeof(object),
            MethodName: "M",
            InputType: typeof(int),
            ResultType: null,
            InputPayloadFormat: JobPayloadFormat.Json,
            ResultPayloadFormat: null,
            Priority: JobPriorityCode.Bulk,
            MaxAttempts: 1,
            EventRecording: EventRecordingCode.Audit,
            AlertProfile: AlertProfileCode.None,
            FiringFailurePolicy: FiringFailurePolicyCode.Continue,
            ScheduledDelivery: ScheduledDeliveryCode.Permanent,
            Invoker: null!,
            DeserializeInput: null!,
            SerializeResult: null
        );
}
