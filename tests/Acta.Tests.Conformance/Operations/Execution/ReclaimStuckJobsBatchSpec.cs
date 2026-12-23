using System.Data.Common;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Execution;

/// <summary>
/// A crash can leave more leases expired than one transaction should settle, so <c>reclaim_stuck_jobs</c> reads a batch
/// a call (<see cref="ReclaimStuckJobsCommand.BatchSize"/>) in the in-flight index's order and answers the row the next
/// call reads on past, and the recovery pass calls until a call answers none. A job another transaction holds is left
/// for the next pass and holds up none behind it.
/// </summary>
[ConformanceSpec(
    "reclaim-stuck-jobs.batch",
    "Reclaim walks stuck jobs a batch at a time",
    Area = "Recovery",
    Contract = "One reclaim call takes at most a batch of stuck jobs and answers where the next reads on, a recovery pass walks them all, and a held job holds up none."
)]
[Deploys("add-numbers")]
public sealed class ReclaimStuckJobsBatchSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<ReclaimStuckJobsBatchSpec>>
{
    private const int Extra = 2;
    private const int Late = 3;

    /// <summary>
    /// A schema of its own, so no other spec's lock hides a row from a claim or a reclaim: the batch is judged on one
    /// call, where a repeat after a short one would also absorb a call that is wrong.
    /// </summary>
    protected override bool OwnSchema => true;

    protected override void ConfigureServices(IServiceCollection services, string testNamespace)
    {
        base.ConfigureServices(services, testNamespace);
        // The namespace's only claimable rows are the enqueued ones.
        services.Configure<JobsOptions>(o => o.Advanced.RunSystemJobs = false);
    }

    [Fact(
        DisplayName = "One call reclaims a batch in the in-flight index's order and answers its last row, and a call from there reclaims the rest"
    )]
    public async Task One_call_reclaims_a_batch_and_answers_its_last_row()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var (worker, first, later) = await StrandMoreThanABatchAsync(ns, ct);
        var execution = Services.GetRequiredService<ExecutionOperations>();

        var call = await execution.ReclaimStuckJobsAsync(ns, releasedWorkerIds: null, after: default, ct);

        // The walk follows the index: the first worker's jobs in id order, then the later worker's.
        Assert.Equal(ReclaimStuckJobsCommand.BatchSize, call.Reclaimed);
        Assert.Equal(new ReclaimCursor(worker, first[ReclaimStuckJobsCommand.BatchSize - 1]), call.Next);
        Assert.Equal(first[ReclaimStuckJobsCommand.BatchSize..].Concat(later).Order(), await ExecutingAsync(ns, ct));

        // From there it takes the first worker's remaining jobs and crosses to the later worker's.
        var rest = await execution.ReclaimStuckJobsAsync(ns, releasedWorkerIds: null, after: call.Next!.Value, ct);

        Assert.Equal(Extra + Late, rest.Reclaimed);
        Assert.Null(rest.Next);
        Assert.Empty(await ExecutingAsync(ns, ct));
    }

    [Fact(DisplayName = "A recovery pass walks every stuck job")]
    public async Task A_pass_reclaims_every_stuck_job()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        await StrandMoreThanABatchAsync(ns, ct);

        var outcome = await Services.GetRequiredService<RecoveryPass>().RunAsync(ns, TestNamespace, releasedWorkerIds: null, ct);

        Assert.Equal(ReclaimStuckJobsCommand.BatchSize + Extra + Late, outcome.ReclaimedJobs);
        Assert.Empty(await ExecutingAsync(ns, ct));
    }

    [Fact(DisplayName = "A batch another transaction holds does not hold up the stuck jobs behind it")]
    public async Task A_held_batch_does_not_hold_up_the_jobs_behind_it()
    {
        Assert.SkipWhen(
            Db.Provider == DbProvider.Sqlite,
            "SQLite runs one writer at a time, so no transaction holds a row a reclaim reads."
        );
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var (worker, first, _) = await StrandMoreThanABatchAsync(ns, ct);
        var held = first[..ReclaimStuckJobsCommand.BatchSize];
        var pass = Services.GetRequiredService<RecoveryPass>();

        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var holder = await HoldAsync(connection, held, ct);
        try
        {
            // The call that reads the held batch takes none of it and still answers where it stopped reading.
            var call = await Services
                .GetRequiredService<ExecutionOperations>()
                .ReclaimStuckJobsAsync(ns, releasedWorkerIds: null, after: default, ct);
            Assert.Equal((0, new ReclaimCursor(worker, held[^1])), (call.Reclaimed, call.Next));

            var behind = await pass.RunAsync(ns, TestNamespace, releasedWorkerIds: null, ct);

            Assert.Equal(Extra + Late, behind.ReclaimedJobs);
            Assert.Equal(held, await ExecutingAsync(ns, ct));
        }
        finally
        {
            await holder.RollbackAsync(ct);
        }

        var rest = await pass.RunAsync(ns, TestNamespace, releasedWorkerIds: null, ct);

        Assert.Equal(ReclaimStuckJobsCommand.BatchSize, rest.ReclaimedJobs);
        Assert.Empty(await ExecutingAsync(ns, ct));
    }

    // More stuck jobs than a call reads, as a crash leaves them, under two workers, first and later as the walk reads
    // them. The first holds a batch and two more, so the walk goes on inside one worker's rows; the later holds three,
    // so it crosses to the next worker's. Answers the first worker and each worker's jobs, in id order.
    private async Task<(int Worker, long[] First, long[] Later)> StrandMoreThanABatchAsync(int ns, CancellationToken ct)
    {
        var registered = await ChaosSpecHelpers.WorkerIdAsync(Db, ns, ct);
        var (_, started) = await WorkerTestOps.StartAsync(
            Services,
            TestNamespace,
            "test",
            "second worker",
            "host-2",
            "test",
            "acta",
            "dotnet",
            1,
            1,
            ct
        );
        // The walk reads by worker id, and a worker started later need not have the higher one.
        var (worker, laterWorker) = (Math.Min(registered, started), Math.Max(registered, started));
        var first = await StrandAsync(ns, worker, ReclaimStuckJobsCommand.BatchSize + Extra, ct);
        var later = await StrandAsync(ns, laterWorker, Late, ct);
        return (worker, first, later);
    }

    // Enqueues the jobs and claims them for the worker under a lease that has lapsed. Answers their ids, in order.
    private async Task<long[]> StrandAsync(int ns, int workerId, int count, CancellationToken ct)
    {
        await Jobs.EnqueueJobsAsync(
            [
                .. Enumerable
                    .Range(0, count)
                    .Select(i => new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(i, 1)))),
            ],
            ct
        );
        // CockroachDB's SKIP LOCKED passes over rows for some milliseconds after their commit, so one claim can miss a few.
        var execution = Services.GetRequiredService<ExecutionOperations>();
        var claimed = new List<long>();
        await SpecWaits.UntilAsync(
            async () =>
            {
                var claim = await execution.ClaimJobsAsync(new ClaimOptions(ns, workerId, MaxBatch: count), leaseTtlSeconds: -5, ct);
                claimed.AddRange(claim.Jobs.Select(j => j.JobId));
                return claimed.Count == count;
            },
            "the worker never claimed every job",
            ct
        );
        return [.. claimed.Order()];
    }

    // Locks the jobs' jobs_state rows on a transaction of its own, as a transaction still writing them does.
    private async Task<DbTransaction> HoldAsync(DbConnection connection, long[] jobIds, CancellationToken ct)
    {
        var transaction = await connection.BeginTransactionAsync(ct);
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        var ids = string.Join(", ", jobIds);
        cmd.CommandText =
            Db.Provider == DbProvider.SqlServer
                ? $"SELECT COUNT(*) FROM {Db.Qualify("jobs_state")} WITH (UPDLOCK, ROWLOCK, FORCESEEK) WHERE job_id IN ({ids})"
                : $"SELECT count(*) FROM (SELECT job_id FROM {Db.Qualify("jobs_state")} WHERE job_id IN ({ids}) FOR UPDATE) k";
        Assert.Equal(jobIds.Length, Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture));
        return transaction;
    }

    private async Task<long[]> ExecutingAsync(int ns, CancellationToken ct) =>
        [
            .. (await Db.From<JobStateEntity>().Where(r => r.NamespaceId == ns && r.Status == JobStatus.Executing).ToListAsync(ct))
                .Select(r => r.Id)
                .Order(),
        ];
}
