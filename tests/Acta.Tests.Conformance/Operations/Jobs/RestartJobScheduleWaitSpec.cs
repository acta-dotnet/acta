using System.Data.Common;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Jobs;

/// <summary>
/// A restart re-charges a finished charged root only while its schedule is live. One that waits on the schedule's state
/// row, held by a retire or by a deploy that drops the schedule, decides on the definition and the schedule as that
/// transaction committed them. SQLite runs one writer at a time, so no restart waits there.
/// </summary>
[ConformanceSpec(
    "restart-job.schedule-wait",
    "Restart waits out a retire or a deploy before it re-charges a root",
    Area = "Control",
    Contract = "A restart of a finished charged root that waited on a retire of its definition, or on a deploy that drops its schedule, is Rejected and charges nothing."
)]
public sealed class RestartJobScheduleWaitSpec : ActaStorageTestBase<ConformanceFixture>
{
    private const string Cron5 = "*/5 * * * *";

    // Each fact holds a definitions or a schedules row and the schedule's state row until the restart waits, which would
    // stall any spec that scans those tables.
    protected override bool OwnSchema => true;

    [Theory(DisplayName = "A restart of a finished charged root behind a retire or a deploy that drops its schedule is Rejected")]
    [InlineData("retire")]
    [InlineData("deploy")]
    public async Task A_restart_behind_the_closing_of_its_schedule_is_rejected(string closing)
    {
        Assert.SkipWhen(Db.Provider == DbProvider.Sqlite, "SQLite runs one writer at a time, so no restart waits on another write.");
        var ct = TestContext.Current.CancellationToken;
        var jobName = Unique("closing");
        var defId = (await DefinitionTestOps.RegisterAsync(Services, TestNamespaceId, [Def(jobName)], ct))[jobName];
        var cursor = new DateTime(DateTime.UtcNow.AddHours(6).Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, DateTimeKind.Utc);
        await ScheduleTestOps.RegisterAsync(
            Services,
            [
                new DefinitionSchedules(
                    NamespaceId: TestNamespaceId,
                    DefinitionId: defId,
                    InputFormatId: 0,
                    Input: ReadOnlyMemory<byte>.Empty,
                    ScheduledDelivery: ScheduledDelivery.PerOccurrence,
                    Schedules: [new SlotSchedule("only", Cron5, null, MisfireStrategy.Skip, ScheduleExpressionKind.Cron, null, cursor)]
                ),
            ],
            ct
        );
        var jobs = Services.GetRequiredService<IJobs>();
        Assert.Equal(
            ControlAction.Applied,
            (await jobs.Schedules.TriggerAsync(new ScheduleLookup(TestNamespace, jobName, "only"), ct: ct)).Action
        );
        var root = Assert.Single(await Db.From<JobEntity>().Where(j => j.DefinitionId == defId).ToListAsync(ct));
        var scheduleId = Assert.Single(await Db.From<ScheduleEntity>().Where(s => s.DefinitionId == defId).ToListAsync(ct)).Id;

        // A cancel finishes the root and releases its charge, so the schedule has capacity free for the restart.
        Assert.Equal(ControlAction.Applied, (await jobs.CancelAsync(new JobRef(root.JobRef), ct: ct)).Action);
        Assert.Equal(0, (await StateAsync(scheduleId, ct)).OutstandingCount);

        // The other transaction mid-flight: the lock taken exclusive, then the definition retired or the schedule orphaned,
        // then the schedule's state row cleared, as RetireDefinition and a deploy's register_schedules write them.
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var held = await connection.BeginTransactionAsync(ct);
        await ScheduleLockGate.HoldAsync(Db, connection, held, TestNamespaceId, exclusive: true, ct);
        await ExecuteAsync(
            connection,
            held,
            closing == "retire"
                ? $"UPDATE {Db.Qualify("definitions")} SET definition_status_code = {(int)DefinitionStatus.Retired}, version = version + 1 WHERE definition_id = {defId}"
                : $"UPDATE {Db.Qualify("schedules")} SET schedule_status_code = {(int)ScheduleStatus.Orphaned}, version = version + 1 WHERE schedule_id = {scheduleId}",
            ct
        );
        await ExecuteAsync(
            connection,
            held,
            $"UPDATE {Db.Qualify("schedules_state")} SET next_occurrence_at_utc = NULL, next_evaluation_at_utc = NULL, "
                + $"evaluation_status_code = {(int)ScheduleEvaluationStatus.Exhausted}, version = version + 1 WHERE schedule_id = {scheduleId}",
            ct
        );

        var restart = jobs.RestartAsync(new JobRef(root.JobRef), ct: ct);
        await LockWaitProbe.WaitAsync(
            Db,
            Db.Provider == DbProvider.SqlServer ? "@p_job_id" : "restart_job_lock",
            LockWait.Row,
            restart,
            held,
            ct
        );
        await held.CommitAsync(ct);

        Assert.Equal(ControlAction.Rejected, (await restart).Action);
        Assert.Equal(JobStatus.Cancelled, (await ReadJobAsync(root.Id, ct)).Status);
        Assert.Equal(0, (await StateAsync(scheduleId, ct)).OutstandingCount);
        var envelope = Assert.Single(
            await Db.From<CheckpointEntity>().Where(c => c.JobId == root.Id && c.Kind == CheckpointKind.Firing).ToListAsync(ct)
        );
        Assert.Equal(CheckpointStatus.Cancelled, envelope.Status);
    }

    private async Task<ScheduleStateEntity> StateAsync(int scheduleId, CancellationToken ct) =>
        Assert.Single(await Db.From<ScheduleStateEntity>().Where(s => s.Id == scheduleId).ToListAsync(ct));

    private static async Task ExecuteAsync(DbConnection connection, DbTransaction transaction, string sql, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = sql;
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync(ct));
    }

    // The handler never runs: the root is finished by a cancel.
    private static JobDescriptor Def(string name) =>
        new(
            JobName: name,
            HandlerType: typeof(object),
            MethodName: "M",
            InputType: typeof(int),
            ResultType: null,
            InputPayloadFormat: JobPayloadFormat.Json,
            ResultPayloadFormat: null,
            Priority: JobPriority.Bulk,
            MaxAttempts: 1,
            EventRecording: EventRecording.Audit,
            AlertProfile: AlertProfile.None,
            FiringFailurePolicy: FiringFailurePolicy.Continue,
            ScheduledDelivery: ScheduledDelivery.PerOccurrence,
            Invoker: null!,
            DeserializeInput: null!,
            SerializeResult: null
        );
}
