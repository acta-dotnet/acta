using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Alerts;

/// <summary>
/// Alert writers race retention's deletes of the jobs they name. For every expired job at once, a raiser repeats an
/// automatic-shaped incident and a resolver closes it while retention deletes the jobs. Every path takes the job row
/// before that job's alert rows (docs/sql-internals.md, "Alert lock order"), so none deadlocks, and a raise that loses
/// to the sweep is refused rather than landing an alert on a deleted job. Deadlock retry is off, so a deadlock fails the
/// test instead of being absorbed by a retry.
/// </summary>
[ConformanceSpec(
    "alerts.purge-race",
    "Alert writers race the job sweep without a deadlock or an orphaned alert",
    Area = "Alerts",
    Contract = "Raising and resolving alerts while retention deletes their jobs never deadlocks and never leaves an alert on a deleted job."
)]
[Deploys("add-numbers")]
public sealed class AlertPurgeRaceSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<AlertPurgeRaceSpec>>
{
    private const int JobsPerRound = 40;
    private const int Rounds = 3;
    private const int RaisesPerJob = 4;

    // One fact holds an alert row locked until the sweep waits on it, which would stall any spec that scans alerts.
    protected override bool OwnSchema => true;

    public enum Writer
    {
        ResolveOfTheJob,
        EscalatedRaiseOfAnotherJob,
        DeliveryUpdate,
        JobSweep,
    }

    // Deterministic, where the races below depend on timing. CockroachDB replays the victim by itself, so a deadlock here can
    // pass the fact, and the run's deadlock count fails instead (DeadlockCensusSpec).
    [Theory(DisplayName = "A writer that waits for a held alert row holds none of the alert's index entries")]
    [InlineData(Writer.ResolveOfTheJob)]
    [InlineData(Writer.EscalatedRaiseOfAnotherJob)]
    [InlineData(Writer.DeliveryUpdate)]
    [InlineData(Writer.JobSweep)]
    public async Task A_writer_waiting_for_a_held_alert_holds_none_of_its_index_entries(Writer writer)
    {
        DeadlockRetryOff.SkipOnSqlite(Services);
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var store = Services.GetRequiredService<AlertsOperations>();
        await SplitAlertsAsync(ct);
        var request = new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(1, 2)));
        var jobs = (await Jobs.EnqueueJobsAsync([request, request], ct)).Jobs;
        foreach (var job in jobs)
        {
            await JobStateStaging.SetStatusAsync(Db, job.JobId, JobStatus.Failed, ct);
        }
        if (writer == Writer.JobSweep)
        {
            await ExpireAsync(jobs[0].JobId, ct);
        }
        var key = $"race:held:{jobs[0].JobId}";
        await RaiseAsync(jobs[0].JobId, AlertKind.FirstFailure, ct, AlertDeliveryStatus.Delivered, key);
        var alert = Assert.Single(await Db.From<AlertEntity>().Where(a => a.DeduplicationKey == key).ToListAsync(ct));

        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var holder = await connection.BeginTransactionAsync(ct);
        await HoldAsync("version = version + 1");
        var writing = writer switch
        {
            Writer.ResolveOfTheJob => store.ResolveAlertsAsync(ns, jobs[0].JobId, long.MaxValue, ct),
            Writer.EscalatedRaiseOfAnotherJob => AlertTestOps.RaiseAsync(
                Services,
                TestNamespace,
                jobs[1].JobId,
                AlertSeverity.Critical,
                AlertKind.FirstFailure,
                "race",
                "race",
                "default",
                AlertDeliveryStatus.Pending,
                key,
                ct
            ),
            Writer.DeliveryUpdate => store.UpdateAlertDeliveryAsync(
                alert.Id,
                alert.Version,
                AlertDeliveryStatus.Failed,
                1,
                DateTime.UtcNow.AddHours(1),
                ct
            ),
            _ => SweepJobsAsync(ns, () => Task.FromResult(true), ct),
        };
        await LockWaitProbe.WaitAsync(Db, "alerts", LockWait.Row, writing, holder, ct);
        await HoldAsync(
            $"resolved_at_utc = created_at_utc, delivery_status_code = 150, job_id = {jobs[1].JobId}, job_ref = '{jobs[1].JobRef.Value}'"
        );
        await holder.CommitAsync(ct);
        await writing;

        // Each writer read the row as it was before the holder changed it, and leaves it as the holder wrote it.
        var left = Assert.Single(await Db.From<AlertEntity>().Where(a => a.Id == alert.Id).ToListAsync(ct));
        Assert.Equal((AlertDeliveryStatus.Suppressed, jobs[1].JobId), (left.DeliveryStatusCode, left.JobId));

        async Task HoldAsync(string assignments)
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = holder;
            cmd.CommandText = $"UPDATE {Db.Qualify("alerts")} SET {assignments} WHERE alert_id = {alert.Id}";
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync(ct));
        }
    }

    private Task SplitAlertsAsync(CancellationToken ct) =>
        CockroachRanges.SplitIndexesAsync(
            Db,
            "alerts",
            [
                "ix_alerts_delivery_due",
                "ix_alerts_namespace_created",
                "ix_alerts_namespace_unresolved",
                "ix_alerts_job",
                "ux_alerts_deduplication_key",
            ],
            ct
        );

    [Fact(
        DisplayName = "Raising, resolving, and sweeping alerts at once never deadlocks, and the next sweep deletes every alert past its retention"
    )]
    public async Task Alert_writers_race_the_alert_sweep()
    {
        DeadlockRetryOff.SkipOnSqlite(Services);
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var store = Services.GetRequiredService<AlertsOperations>();
        await SplitAlertsAsync(ct);

        for (var round = 0; round < Rounds; round++)
        {
            var ids = await TerminalJobsWithAlertsAsync(round, ct);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var racers = new List<Task>();
            foreach (var id in ids)
            {
                racers.Add(Run(start, () => RaiseRepeatedlyAsync(id, ct), ct));
                racers.Add(Run(start, () => store.ResolveAlertsAsync(ns, id, long.MaxValue, ct), ct));
            }
            racers.Add(Run(start, () => RetentionTestOps.PurgeAsync(Services, ns, -1, 25, 50, ct), ct));

            start.SetResult();
            await Task.WhenAll(racers);
            await RetentionTestOps.PurgeAsync(Services, ns, -1, 25, 50, ct);

            foreach (var chunk in ids.Chunk(20).Select(c => c.Select(id => (long?)id).ToList()))
            {
                Assert.Empty(await Db.From<AlertEntity>().Where(a => chunk.Contains(a.JobId)).ToListAsync(ct));
            }
        }
    }

    [Fact(DisplayName = "An alert another job's raise takes over while retention deletes its first job stays with the job that took it")]
    public async Task An_alert_moved_to_another_job_survives_the_sweep_of_its_first()
    {
        DeadlockRetryOff.SkipOnSqlite(Services);
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var request = new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(1, 2)));
        var jobs = (await Jobs.EnqueueJobsAsync([request, request], ct)).Jobs;
        var (expired, kept) = (jobs[0], jobs[1]);
        await JobStateStaging.SetStatusAsync(Db, expired.JobId, JobStatus.Failed, ct);
        await JobStateStaging.SetStatusAsync(Db, kept.JobId, JobStatus.Failed, ct);
        await ExpireAsync(expired.JobId, ct);
        var key = $"race:moved:{expired.JobId}";
        await RaiseAsync(expired.JobId, AlertKind.FirstFailure, ct, AlertDeliveryStatus.Delivered, key);
        var alert = Assert.Single(await Db.From<AlertEntity>().Where(a => a.DeduplicationKey == key).ToListAsync(ct));

        // A deduplicated raise moves the open alert to the job that raised it, under that job's row alone. This is that
        // move, held uncommitted, so the sweep reads the alert as its expired job's and then waits on the row.
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var move = await connection.BeginTransactionAsync(ct);
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = move;
            cmd.CommandText =
                $"UPDATE {Db.Qualify("alerts")} SET job_id = {kept.JobId}, job_ref = '{kept.JobRef.Value}', "
                + $"occurrence_count = occurrence_count + 1 WHERE alert_id = {alert.Id}";
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync(ct));
        }

        var sweep = SweepJobsAsync(ns, () => Task.FromResult(true), ct);
        await LockWaitProbe.WaitAsync(
            Db,
            Db.Provider == DbProvider.SqlServer ? "@job_del" : "purge_expired_jobs_ids",
            LockWait.Row,
            sweep,
            move,
            ct
        );
        await move.CommitAsync(ct);
        await sweep;

        Assert.Null(await Db.From<JobEntity>().Where(j => j.Id == expired.JobId).SingleOrDefaultAsync(ct));
        var moved = Assert.Single(await Db.From<AlertEntity>().Where(a => a.DeduplicationKey == key).ToListAsync(ct));
        Assert.Equal(kept.JobId, moved.JobId);
    }

    private Task ExpireAsync(long jobId, CancellationToken ct) =>
        Db.ExecuteRawAsync(
            "UPDATE {schema}.jobs_state SET retention_until_utc = @p_due WHERE job_id = @p_id",
            ct,
            ("@p_due", DateTime.UtcNow.AddDays(-1)),
            ("@p_id", jobId)
        );

    [Fact(DisplayName = "Retention deleting finished jobs while their alerts are raised and resolved never deadlocks or orphans an alert")]
    public async Task Alert_writers_race_the_retention_job_sweep()
    {
        DeadlockRetryOff.SkipOnSqlite(Services);
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var store = Services.GetRequiredService<AlertsOperations>();
        await SplitAlertsAsync(ct);
        var ids = await TerminalJobsWithAlertsAsync(round: 0, ct, AlertDeliveryStatus.Delivered);

        // Each pair is a job past its retention and one that stays, and the expired one holds an alert on a key they share.
        var pairs = ids.Chunk(2).Select(p => (Expired: p[0], Kept: p[1], Key: $"race:pair:{p[0]}")).ToList();
        foreach (var (expired, _, key) in pairs)
        {
            await RaiseAsync(expired, AlertKind.FirstFailure, ct, AlertDeliveryStatus.Delivered, key);
            await ExpireAsync(expired, ct);
        }

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var racers = new List<Task>();
        foreach (var (expired, kept, key) in pairs)
        {
            racers.Add(Run(start, () => RaiseRepeatedlyAsync(expired, ct, AlertDeliveryStatus.Delivered), ct));
            racers.Add(Run(start, () => store.ResolveAlertsAsync(ns, expired, long.MaxValue, ct), ct));
            racers.Add(Run(start, () => RaiseSharedAsync(kept, key, ct), ct));
        }
        racers.Add(Run(start, () => SweepJobsAsync(ns, () => Task.FromResult(true), ct), ct));
        racers.Add(Run(start, () => SweepJobsAsync(ns, () => Task.FromResult(true), ct), ct));

        start.SetResult();
        await Task.WhenAll(racers);

        // Every alert left on an expired job is settled, so one more sweep takes them all, and an alert that outlived
        // its job would stay.
        var expiredIds = pairs.Select(p => p.Expired).ToList();
        var gone = expiredIds.Select(id => (long?)id).ToList();
        await SweepJobsAsync(ns, async () => await Db.From<JobEntity>().Where(j => expiredIds.Contains(j.Id)).CountAsync(ct) == 0, ct);
        Assert.Empty(await Db.From<AlertEntity>().Where(a => gone.Contains(a.JobId)).ToListAsync(ct));
        foreach (var (_, kept, key) in pairs)
        {
            var moved = await Db.From<AlertEntity>().Where(a => a.DeduplicationKey == key && a.ResolvedAtUtc == null).ToListAsync(ct);
            Assert.Equal(kept, Assert.Single(moved).JobId);
        }
    }

    // The job that stays is the only raiser of the shared key during the race, so once it holds the open alert the count
    // only climbs: one that starts over means the sweep deleted the alert as if it still belonged to the expired job.
    private async Task RaiseSharedAsync(long jobId, string key, CancellationToken ct)
    {
        var last = 0;
        for (var i = 0; i < RaisesPerJob; i++)
        {
            var count = (await RaiseAsync(jobId, AlertKind.FirstFailure, ct, AlertDeliveryStatus.Delivered, key)).OccurrenceCount;
            Assert.True(i == 0 || count == last + 1, $"the alert job {jobId} had taken started over at {count} after {last}");
            last = count;
        }
    }

    // Only the job section deletes: the window is far from due.
    private Task SweepJobsAsync(int ns, Func<Task<bool>> settled, CancellationToken ct) =>
        RetentionTestOps.PurgeUntilAsync(Services, ns, 100_000, 25, 50, settled, ct);

    private static Task Run(TaskCompletionSource start, Func<Task> action, CancellationToken ct) =>
        Task.Run(
            async () =>
            {
                await start.Task;
                await action();
            },
            ct
        );

    // A raise that loses to the sweep meets a missing job and is refused; any other failure fails the fact.
    private async Task RaiseRepeatedlyAsync(long jobId, CancellationToken ct, AlertDeliveryStatus delivery = AlertDeliveryStatus.Pending)
    {
        for (var i = 0; i < RaisesPerJob; i++)
        {
            try
            {
                var kind = i % 2 == 0 ? AlertKind.FirstFailure : AlertKind.FinalFailure;
                await RaiseAsync(jobId, kind, ct, delivery);
            }
            catch (ArgumentException)
            {
                return;
            }
        }
    }

    private Task<RaiseAlertResponse> RaiseAsync(
        long jobId,
        AlertKind kind,
        CancellationToken ct,
        AlertDeliveryStatus delivery = AlertDeliveryStatus.Pending,
        string? key = null
    ) =>
        AlertTestOps.RaiseAsync(
            Services,
            TestNamespace,
            jobId,
            AlertSeverity.Warning,
            kind,
            "race",
            "race",
            "default",
            delivery,
            key ?? $"auto:race:{jobId}:{kind.Code}:none",
            ct
        );

    private async Task<List<long>> TerminalJobsWithAlertsAsync(
        int round,
        CancellationToken ct,
        AlertDeliveryStatus delivery = AlertDeliveryStatus.Pending
    )
    {
        var outcomes = (
            await Jobs.EnqueueJobsAsync(
                [
                    .. Enumerable
                        .Range(0, JobsPerRound)
                        .Select(i => new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(round, i)))),
                ],
                ct
            )
        ).Jobs;
        var ids = outcomes.Select(o => o.JobId).ToList();
        await Db.ExecuteRawAsync(
            $"UPDATE {{schema}}.jobs_state SET job_status_code = @p_status WHERE job_id IN ({string.Join(", ", ids)})",
            ct,
            ("@p_status", (byte)JobStatus.Failed)
        );
        foreach (var id in ids)
        {
            await RaiseAsync(id, AlertKind.FirstFailure, ct, delivery);
            await RaiseAsync(id, AlertKind.FinalFailure, ct, delivery);
        }
        return ids;
    }
}
