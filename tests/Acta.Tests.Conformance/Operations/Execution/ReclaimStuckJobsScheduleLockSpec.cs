using System.Data.Common;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Execution;

/// <summary>
/// Crash recovery's reclaim settles firings as a completion does, so it takes its namespace's schedule lock shared before
/// any row lock and waits out a retire that holds the lock exclusive. SQLite runs one writer at a time and takes no such
/// lock.
/// </summary>
[ConformanceSpec(
    "reclaim-stuck-jobs.schedule-lock",
    "Reclaim waits out a retire before it settles a firing",
    Area = "Recovery",
    Contract = "A reclaim that settles a firing waits for a retire holding the schedule lock and pauses none of the retired definition's schedules."
)]
public sealed class ReclaimStuckJobsScheduleLockSpec : ActaStorageTestBase<ConformanceFixture>
{
    private const string Cron5 = "*/5 * * * *";

    // The fact holds the namespace's schedule lock and a schedules row until the reclaim waits, which would stall any spec
    // that scans schedules.
    protected override bool OwnSchema => true;

    [Fact(DisplayName = "A reclaim that fails a charged root for good behind a retire leaves the retired schedule as the retire left it")]
    public async Task A_reclaim_behind_a_retire_pauses_nothing()
    {
        Assert.SkipWhen(Db.Provider == DbProvider.Sqlite, "SQLite runs one writer at a time, so no reclaim waits on a retire.");
        var ct = TestContext.Current.CancellationToken;
        var jobName = Unique("retiring");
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
                    ScheduledDelivery: ScheduledDeliveryCode.PerOccurrence,
                    Schedules:
                    [
                        new SlotSchedule("only", Cron5, null, MisfireStrategyCode.Skip, ScheduleExpressionKindCode.Cron, null, cursor),
                    ]
                ),
            ],
            ct
        );
        var schedules = Services.GetRequiredService<IJobs>().Schedules;
        Assert.Equal(
            ControlAction.Applied,
            (await schedules.TriggerAsync(new ScheduleLookup(TestNamespace, jobName, "only"), ct: ct)).Action
        );
        var rootId = Assert.Single(await Db.From<JobEntity>().Where(j => j.DefinitionId == defId).ToListAsync(ct)).Id;
        await StrandAsync(rootId, ct);

        // A retire mid-flight: the lock taken exclusive, then the definition and its schedules written, as RetireDefinition does.
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var retire = await connection.BeginTransactionAsync(ct);
        await ScheduleLockGate.HoldAsync(Db, connection, retire, TestNamespaceId, exclusive: true, ct);
        await ExecuteAsync(
            connection,
            retire,
            $"UPDATE {Db.Qualify("definitions")} SET definition_status_code = {(byte)DefinitionStatusCode.Retired}, version = version + 1 WHERE definition_id = {defId}",
            ct
        );
        await ExecuteAsync(
            connection,
            retire,
            $"UPDATE {Db.Qualify("schedules")} SET timing_fingerprint = 'retired', version = version + 1 WHERE definition_id = {defId}",
            ct
        );

        var reclaim = Services
            .GetRequiredService<ExecutionOperations>()
            .ReclaimStuckJobsAsync(TestNamespaceId, releasedWorkerIds: null, after: default, ct);
        await LockWaitProbe.WaitAsync(Db, "reclaim_stuck_jobs", LockWait.ApplicationLock, reclaim, retire, ct);
        await retire.CommitAsync(ct);

        Assert.Equal(1, (await reclaim).Reclaimed);
        Assert.Equal(JobStatusCode.Failed, (await ReadJobAsync(rootId, ct)).Status);
        var schedule = Assert.Single(await Db.From<ScheduleEntity>().Where(s => s.DefinitionId == defId).ToListAsync(ct));
        Assert.Equal((ScheduleStatusCode.Active, null), (schedule.Status, schedule.PauseMessage));
        Assert.Equal(0, await CountEventsAsync(rootId, EventCode.SchedulePaused, ct));
    }

    /// <summary>Leaves the root as a worker that died mid-attempt leaves it: Executing its only attempt under a lapsed lease.</summary>
    private async Task StrandAsync(long jobId, CancellationToken ct)
    {
        var (_, workerId) = await WorkerTestOps.StartAsync(
            Services,
            TestNamespace,
            "test",
            null,
            "reclaim-host",
            "v1",
            null,
            null,
            4248,
            4,
            ct
        );
        await Db.ExecuteRawAsync(
            "UPDATE {schema}.jobs_state SET job_status_code = @p_status, execution_number = 1, leased_by_worker_id = @p_worker, "
                + "lease_expires_at_utc = @p_expires WHERE job_id = @p_id",
            ct,
            ("@p_status", (byte)JobStatusCode.Executing),
            ("@p_worker", workerId),
            ("@p_expires", DateTime.UtcNow.AddMinutes(-5)),
            ("@p_id", jobId)
        );
    }

    private static async Task ExecuteAsync(DbConnection connection, DbTransaction transaction, string sql, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = sql;
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync(ct));
    }

    // One attempt, so the reclaim fails the root for good, under the policy that pauses its schedule.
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
            FiringFailurePolicy: FiringFailurePolicyCode.Pause,
            ScheduledDelivery: ScheduledDeliveryCode.PerOccurrence,
            Invoker: null!,
            DeserializeInput: null!,
            SerializeResult: null
        );
}
