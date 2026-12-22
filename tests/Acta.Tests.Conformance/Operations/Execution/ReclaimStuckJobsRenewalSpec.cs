using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Execution;

/// <summary>
/// A heartbeat that comes late renews a lease the reclaim has already read as lapsed. The reclaim locks a stuck row's
/// worker before the row, the order the heartbeat takes them, so it waits for that heartbeat and then judges the row
/// again under the row's own lock.
/// </summary>
[ConformanceSpec(
    "reclaim-stuck-jobs.renewed-lease",
    "Reclaim leaves a job whose lease was renewed while it waited",
    Area = "Recovery",
    Contract = "A reclaim that read a job as stuck and then waited on the heartbeat renewing its lease leaves the job running under the renewed lease, with no failure charged."
)]
[Deploys("add-numbers")]
public sealed class ReclaimStuckJobsRenewalSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<ReclaimStuckJobsRenewalSpec>>
{
    // The fact holds a written workers row until the reclaim waits on it, which would stall any spec that scans workers.
    protected override bool OwnSchema => true;

    [Fact(DisplayName = "A lease renewed while the reclaim waits on its worker's row is not reclaimed")]
    public async Task A_lease_renewed_while_the_reclaim_waits_is_not_reclaimed()
    {
        Assert.SkipWhen(Db.Provider == DbProvider.Sqlite, "SQLite runs one writer at a time, so no reclaim waits on a heartbeat.");
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var workerId = await ChaosSpecHelpers.WorkerIdAsync(Db, ns, ct);
        var jobId = (await ChaosSpecHelpers.EnqueueAddNumbersAsync(Services, Jobs, TestNamespace, ct)).JobId;
        await ChaosSpecHelpers.StrandExecutingAsync(Services, ns, workerId, jobId, ct);
        var stuck = await ReadJobAsync(jobId, ct);

        // A late heartbeat mid-flight, as extend_worker_leases writes: its worker's row first, the lease after. The
        // reclaim locks that row only for a worker a stuck job names, so its wait there says it has read the job as stuck.
        // The new expiry is over a day out, so no stall of the run turns it into a lapsed one.
        var renewed = DateTime.UtcNow.Date.AddDays(2);
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var heartbeat = await connection.BeginTransactionAsync(ct);
        await ExtendAsync("workers", "expires_at_utc", "worker_id", workerId);
        var reclaim = Services
            .GetRequiredService<ExecutionOperations>()
            .ReclaimStuckJobsAsync(ns, releasedWorkerIds: null, after: default, ct);
        await LockWaitProbe.WaitAsync(Db, "reclaim_stuck_jobs", LockWait.Row, reclaim, heartbeat, ct);
        await ExtendAsync("jobs_state", "lease_expires_at_utc", "job_id", jobId);
        await heartbeat.CommitAsync(ct);

        // The version says the reclaim wrote nothing to the row: a renewal leaves it, and every reclaim moves it.
        Assert.Equal(0, (await reclaim).Reclaimed);
        var job = await ReadJobAsync(jobId, ct);
        Assert.Equal(
            (JobStatus.Executing, stuck.ExecutionNumber, workerId, renewed, stuck.FailureCount, stuck.Version),
            (job.Status, job.ExecutionNumber, job.LeasedByWorkerId, job.LeaseExpiresAtUtc, job.FailureCount, job.Version)
        );
        Assert.Equal(0, await CountReasonAsync(jobId, EventReason.LeaseExpired, ct));

        async Task ExtendAsync(string table, string column, string key, long id)
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = heartbeat;
            cmd.CommandText = $"UPDATE {Db.Qualify(table)} SET {column} = @p_expires WHERE {key} = {id}";
            cmd.AddParameter("@p_expires", renewed, typeof(DateTime), Db.Provider);
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync(ct));
        }
    }
}
