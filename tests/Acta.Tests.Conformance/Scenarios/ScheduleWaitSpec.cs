using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// A firing's completion that waited on its slot decides on the slot's schedules as the slot's holder committed them.
/// Each fact stops the holder on a row a blocker holds, after the holder took the slot's <c>jobs_state</c> row, starts
/// the completion, which then queues on the slot, and releases the blocker. SQLite runs one writer at a time, so no
/// completion waits there on another writer.
/// </summary>
[ConformanceSpec(
    "schedule.wait",
    "A completion that waited on its slot reads what the slot's holder committed",
    Area = "Scheduling",
    Contract = "A completion that waited on an admission, a pause or a resume holding its slot decides on the schedules as that holder committed them."
)]
public sealed class ScheduleWaitSpec : ActaStorageTestBase<ConformanceFixture>
{
    private const string Cron5 = "*/5 * * * *";
    private const int Attempt = 1;

    // Each fact holds a schedules row locked until a holder waits on it, which would stall any spec that scans schedules.
    protected override bool OwnSchema => true;

    private ISchedules Schedules => Services.GetRequiredService<IActaOperations>().Schedules;

    [Fact(DisplayName = "A completion that waited on an admission parking its member on the busy slot wakes that member")]
    public async Task A_completion_behind_an_admission_wakes_the_parked_member()
    {
        SkipOnSqlite();
        var ct = TestContext.Current.CancellationToken;
        var now = FloorSeconds(DateTime.UtcNow);
        var (slotId, scheduleId) = await RegisterAsync(Unique("parked"), FiringFailurePolicyCode.Continue, now.AddMinutes(-1), ct);
        var workerId = await LeaseInFlightAsync(slotId, ct);
        var plan = await PlanAsync(now, ct);
        Assert.False(Assert.Single(plan.Groups).Admit);

        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var blocker = await RowLockGate.HoldAsync(Db, connection, "schedules_state", "schedule_id", scheduleId, ct);
        var admission = Services.GetRequiredService<AdmitScheduleFiringsHandler>().HandleAsync(plan, ct);
        var admissionSql = Db.Provider == DbProvider.SqlServer ? "@p_groups" : "admit_schedule_firings_lock";
        await LockWaitProbe.WaitAsync(Db, admissionSql, LockWait.Row, admission, blocker, ct);
        var completion = CompleteAsync(slotId, workerId, succeeded: true, ct);
        await LockWaitProbe.WaitAsync(Db, "complete_executions", LockWait.Row, completion, ct);
        await blocker.RollbackAsync(ct);

        Assert.True(Assert.Single((await admission).Groups).Applied);
        Assert.Equal(CompleteExecutionsAction.Completed, (await completion).Action);
        var member = Assert.Single(await ScheduleTestOps.ReadAsync(Db, slotId, ct));
        Assert.Equal(ScheduleEvaluationStatusCode.Scheduled, member.EvaluationStatus);
        Assert.NotNull(member.NextEvaluationAtUtc);
    }

    [Fact(DisplayName = "A failed firing's completion that waited on a timed pause of its schedule leaves the operator's pause as it is")]
    public async Task A_failed_firing_behind_a_pause_keeps_the_operators_pause()
    {
        SkipOnSqlite();
        var ct = TestContext.Current.CancellationToken;
        var jobName = Unique("paused");
        var (slotId, scheduleId) = await RegisterAsync(
            jobName,
            FiringFailurePolicyCode.Pause,
            FloorSeconds(DateTime.UtcNow.AddHours(6)),
            ct
        );
        var workerId = await LeaseInFlightAsync(slotId, ct);
        var until = FloorSeconds(DateTime.UtcNow.AddHours(1));

        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var blocker = await RowLockGate.HoldAsync(Db, connection, "schedules", "schedule_id", scheduleId, ct);
        var pause = Schedules.PauseAsync(Lookup(jobName), until, "maintenance", ct: ct);
        await LockWaitProbe.WaitAsync(Db, VerbSql("pause_schedule"), LockWait.Row, pause, blocker, ct);
        var completion = CompleteAsync(slotId, workerId, succeeded: false, ct);
        await LockWaitProbe.WaitAsync(Db, "complete_executions", LockWait.Row, completion, ct);
        await blocker.RollbackAsync(ct);

        Assert.Equal(ControlAction.Applied, (await pause).Action);
        Assert.Equal(CompleteExecutionsAction.Completed, (await completion).Action);
        var schedule = Assert.Single(await ScheduleTestOps.ReadAsync(Db, slotId, ct));
        Assert.Equal((ScheduleStatusCode.Paused, until, "maintenance"), (schedule.Status, schedule.PausedUntilUtc, schedule.PauseMessage));
        Assert.Equal(1, await CountEventsAsync(slotId, EventCode.SchedulePaused, ct));
    }

    [Fact(DisplayName = "A failed firing's completion that waited on a resume of its schedule pauses it by the firing failure policy")]
    public async Task A_failed_firing_behind_a_resume_pauses_the_schedule()
    {
        SkipOnSqlite();
        var ct = TestContext.Current.CancellationToken;
        var jobName = Unique("resumed");
        var (slotId, scheduleId) = await RegisterAsync(
            jobName,
            FiringFailurePolicyCode.Pause,
            FloorSeconds(DateTime.UtcNow.AddHours(6)),
            ct
        );
        Assert.Equal(ControlAction.Applied, (await Schedules.PauseAsync(Lookup(jobName), ct: ct)).Action);
        var workerId = await LeaseInFlightAsync(slotId, ct);

        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var blocker = await RowLockGate.HoldAsync(Db, connection, "schedules", "schedule_id", scheduleId, ct);
        var resume = Schedules.ResumeAsync(Lookup(jobName), ct: ct);
        await LockWaitProbe.WaitAsync(Db, VerbSql("resume_schedule"), LockWait.Row, resume, blocker, ct);
        var completion = CompleteAsync(slotId, workerId, succeeded: false, ct);
        await LockWaitProbe.WaitAsync(Db, "complete_executions", LockWait.Row, completion, ct);
        await blocker.RollbackAsync(ct);

        Assert.Equal(ControlAction.Applied, (await resume).Action);
        Assert.Equal(CompleteExecutionsAction.Completed, (await completion).Action);
        var schedule = Assert.Single(await ScheduleTestOps.ReadAsync(Db, slotId, ct));
        Assert.Equal((ScheduleStatusCode.Paused, null), (schedule.Status, schedule.PausedUntilUtc));
        Assert.Equal(2, await CountEventsAsync(slotId, EventCode.SchedulePaused, ct));
    }

    // A verb's statement that locks the schedule's row after the slot's.
    private string VerbSql(string stem) => Db.Provider == DbProvider.SqlServer ? "@p_schedule_id" : stem + "_lock";

    private void SkipOnSqlite() =>
        Assert.SkipWhen(
            Db.Provider == DbProvider.Sqlite,
            "SQLite runs one writer at a time, so no completion waits on a slot another holds."
        );

    private ScheduleLookup Lookup(string jobName) => new(TestNamespace, jobName, "only");

    /// <summary>One definition under <paramref name="policy"/> with one Skip schedule at <paramref name="cursor"/>: its slot and schedule.</summary>
    private async Task<(long SlotId, int ScheduleId)> RegisterAsync(
        string jobName,
        FiringFailurePolicyCode policy,
        DateTime cursor,
        CancellationToken ct
    )
    {
        var defId = (
            await DefinitionTestOps.RegisterAsync(Services, TestNamespaceId, [Def(jobName) with { FiringFailurePolicy = policy }], ct)
        )[jobName];
        var definition = new DefinitionSchedules(
            NamespaceId: TestNamespaceId,
            DefinitionId: defId,
            InputFormatId: 0,
            Input: ReadOnlyMemory<byte>.Empty,
            ScheduledDelivery: ScheduledDeliveryCode.Permanent,
            Schedules: [new SlotSchedule("only", Cron5, null, MisfireStrategyCode.Skip, ScheduleExpressionKindCode.Cron, null, cursor)]
        );
        var slotId = (await ScheduleTestOps.RegisterAsync(Services, [definition], ct))[defId];
        return (slotId, Assert.Single(await ScheduleTestOps.ReadAsync(Db, slotId, ct)).Config.Id);
    }

    /// <summary>Leaves the slot Executing a firing under a worker of the test's namespace, and answers that worker.</summary>
    private async Task<int> LeaseInFlightAsync(long slotId, CancellationToken ct)
    {
        var (_, workerId) = await WorkerTestOps.StartAsync(
            Services,
            TestNamespace,
            "test",
            null,
            "wait-host",
            "v1",
            null,
            null,
            4247,
            4,
            ct
        );
        await Db.ExecuteRawAsync(
            "UPDATE {schema}.jobs_state SET job_status_code = @p_status, execution_number = @p_attempt, leased_by_worker_id = @p_worker, "
                + "lease_expires_at_utc = @p_expires WHERE job_id = @p_id",
            ct,
            ("@p_status", (byte)JobStatusCode.Executing),
            ("@p_attempt", Attempt),
            ("@p_worker", workerId),
            ("@p_expires", DateTime.UtcNow.AddMinutes(5)),
            ("@p_id", slotId)
        );
        return workerId;
    }

    /// <summary>The firing's landing, the slot back to Idle: a success, or a failure that spent the budget.</summary>
    private Task<CompleteExecutionsRow> CompleteAsync(long slotId, int workerId, bool succeeded, CancellationToken ct) =>
        Services
            .GetRequiredService<ExecutionOperations>()
            .CompleteAsync(
                workerId,
                new CompleteExecutionsValues(
                    slotId,
                    Attempt,
                    succeeded,
                    JobPayloadFormat.None.Id,
                    ReadOnlyMemory<byte>.Empty,
                    succeeded ? EventCode.JobExecutionSucceeded : EventCode.JobFailed,
                    null,
                    null,
                    null,
                    null,
                    0,
                    null
                )
                {
                    FinalStatus = JobStatusCode.Idle,
                },
                ct
            );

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

    private static DateTime FloorSeconds(DateTime t) => new(t.Ticks - (t.Ticks % TimeSpan.TicksPerSecond), t.Kind);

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
