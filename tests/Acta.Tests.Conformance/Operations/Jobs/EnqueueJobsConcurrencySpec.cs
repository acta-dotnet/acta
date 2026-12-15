using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Jobs;

/// <summary>
/// Concurrent producers batch-enqueue into one namespace at the same time, at the size the Anvil
/// enqueue-batch cell uses (1000-row calls, tens of thousands of rows in all), which is the regime where
/// SQL Server picks page locks and set-based plans. Deadlock retry is off for this spec, so a deadlock
/// fails the test instead of being absorbed by a retry, and it runs on a schema of its own, so only its own
/// producers can form one. SQLite runs one writer at a time, so it runs a smaller load that proves the
/// same contract.
/// </summary>
[ConformanceSpec(
    "enqueue-jobs.concurrent-batches",
    "Concurrent batch producers in one namespace never deadlock each other",
    Area = "Enqueue",
    Contract = "Batch enqueues racing into one namespace all land without a deadlock, unlaned ones as Ready and laned ones in batch order behind their lane head."
)]
[Deploys("add-numbers")]
public sealed class EnqueueJobsConcurrencySpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<EnqueueJobsConcurrencySpec>>
{
    private const int Producers = 4;
    private const int BatchSize = 1000;
    private const int Lanes = 4;

    protected override bool OwnSchema => true;

    protected override void ConfigureServices(IServiceCollection services, string testNamespace)
    {
        base.ConfigureServices(services, testNamespace);
        var provider = services.Last(d => d.ServiceType == typeof(SqlProviderOptions));
        services.Remove(provider);
        services.AddSingleton(sp =>
        {
            var options = (SqlProviderOptions)provider.ImplementationFactory!(sp);
            options.Advanced.CommandTimeout = TimeSpan.FromMinutes(2);
            return options;
        });
    }

    [Fact(DisplayName = "A batch row deduplicated against a producer that commits while the batch waits returns that producer's job")]
    public async Task A_batch_row_deduplicated_against_a_concurrent_commit_returns_the_winner()
    {
        if (Services.GetRequiredService<ISqlDialect>().Provider == DbProvider.Sqlite)
        {
            Assert.Skip("SQLite has one writer: the batch cannot start until the producer commits.");
        }
        var ct = TestContext.Current.CancellationToken;
        var key = Unique("race-key");
        await using var conn = await Db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var winner = await Jobs.EnqueueAsync(
            tx,
            new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(1, 1)), IdempotencyKey: key),
            ct
        );

        // The batch meets the uncommitted key and waits on it; the producer then commits.
        var batch = Jobs.EnqueueJobsAsync(
            [
                new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 2)), IdempotencyKey: key),
                new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(3, 3))),
            ],
            ct
        );
        await Task.Delay(500, ct);
        Assert.False(batch.IsCompleted, "the batch did not wait on the uncommitted key");
        await tx.CommitAsync(ct);
        var outcomes = (await batch).Jobs;

        Assert.Equal((EnqueueJobAction.Deduplicated, winner.JobId), (outcomes[0].Action, outcomes[0].JobId));
        Assert.Equal(winner.JobRef, outcomes[0].JobRef);
        Assert.Equal(EnqueueJobAction.Inserted, outcomes[1].Action);
    }

    [Fact(DisplayName = "A batch of children of two parents locks the parents in one order, whichever its rows name first")]
    public async Task A_batch_locks_its_parents_in_one_order()
    {
        if (Services.GetRequiredService<ISqlDialect>().Provider == DbProvider.Sqlite)
        {
            Assert.Skip("SQLite has one writer: a batch never holds one parent while it waits for another.");
        }
        var ct = TestContext.Current.CancellationToken;
        var one = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(1, 1))), ct);
        var two = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 2))), ct);
        // The parents are locked in id order.
        var (first, second) = one.JobId < two.JobId ? (one.JobId, two.JobId) : (two.JobId, one.JobId);
        await CockroachRanges.SplitAsync(Db, "jobs", [first, second], ct);
        await using var holder = await Db.OpenConnectionAsync(ct);
        await using var held = await holder.BeginTransactionAsync(ct);
        await JobRowLock.TakeAsync(Db, held, "jobs", first, noWait: false, ct);

        // The batch names the second parent first and waits for the first, which it takes before the second.
        var batch = Jobs.EnqueueJobsAsync([Child(second), Child(first)], ct);
        await LockWaitProbe.WaitAsync(Db, "enqueue_jobs", LockWait.Row, batch, held, ct);
        await using (var other = await Db.OpenConnectionAsync(ct))
        await using (var free = await other.BeginTransactionAsync(ct))
        {
            await JobRowLock.TakeAsync(Db, free, "jobs", second, noWait: true, ct);
        }

        await held.CommitAsync(ct);
        Assert.All((await batch).Jobs, child => Assert.Equal(EnqueueJobAction.Inserted, child.Action));

        EnqueueJobRequest Child(long parent) =>
            new(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(3, 3)), ParentJobId: parent);
    }

    [Fact(DisplayName = "Four producers racing 1000-row unlaned batches into one namespace all land as Ready")]
    public async Task Concurrent_unlaned_batches_all_land()
    {
        DeadlockRetryOff.SkipOnSqlite(Services);
        var ct = TestContext.Current.CancellationToken;
        var batchesPerProducer = BatchesPerProducer(unlaned: true);

        var batches = await RaceAsync(batchesPerProducer, lane: null, ct);

        var ids = batches.SelectMany(b => b).ToList();
        Assert.Equal(Producers * batchesPerProducer * BatchSize, ids.Distinct().Count());
        var statuses = await StatusesAsync(ct);
        Assert.All(ids, id => Assert.Equal(JobStatus.Ready, statuses[id].Status));
        Assert.All(ids, id => Assert.Null(statuses[id].LaneId));
    }

    [Fact(DisplayName = "Four producers racing 1000-row batches over shared lanes land in batch order behind one head per lane")]
    public async Task Concurrent_laned_batches_keep_lane_order()
    {
        DeadlockRetryOff.SkipOnSqlite(Services);
        var ct = TestContext.Current.CancellationToken;
        var batchesPerProducer = BatchesPerProducer(unlaned: false);

        var batches = await RaceAsync(batchesPerProducer, lane: i => $"lane-{i % Lanes}", ct);

        var ids = batches.SelectMany(b => b).ToList();
        Assert.Equal(Producers * batchesPerProducer * BatchSize, ids.Distinct().Count());

        // Each lane's position order within a call equals the batch order; job ids promise no order.
        var statuses = await StatusesAsync(ct);
        foreach (var batch in batches)
        {
            foreach (var laneRows in batch.GroupBy(id => statuses[id].LaneId))
            {
                var positions = laneRows.Select(id => statuses[id].LanePosition).ToList();
                Assert.True(
                    positions.Zip(positions.Skip(1)).All(pair => pair.First < pair.Second),
                    "a batch's rows of a lane must take rising positions"
                );
            }
        }

        var byLane = ids.GroupBy(id => statuses[id].LaneId).ToList();
        Assert.Equal(Lanes, byLane.Count);
        foreach (var lane in byLane)
        {
            Assert.NotNull(lane.Key);
            var ordered = lane.OrderBy(id => statuses[id].LanePosition).ToList();
            Assert.Equal(JobStatus.Ready, statuses[ordered[0]].Status);
            Assert.All(ordered.Skip(1), id => Assert.Equal(JobStatus.Blocked, statuses[id].Status));
        }
    }

    private int BatchesPerProducer(bool unlaned) =>
        Services.GetRequiredService<ISqlDialect>().Provider == DbProvider.Sqlite ? 2
        : unlaned ? 10
        : 5;

    /// <summary>Runs every producer at once and returns each batch's job ids in ordinal order.</summary>
    private async Task<List<long[]>> RaceAsync(int batchesPerProducer, Func<int, string>? lane, CancellationToken ct)
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var producers = Enumerable
            .Range(0, Producers)
            .Select(p =>
                Task.Run(
                    async () =>
                    {
                        await start.Task;
                        var ids = new List<long[]>(batchesPerProducer);
                        for (var b = 0; b < batchesPerProducer; b++)
                        {
                            var outcomes = (await Jobs.EnqueueJobsAsync(Batch(p, b, lane), ct)).Jobs;
                            Assert.All(outcomes, o => Assert.Equal(EnqueueJobAction.Inserted, o.Action));
                            ids.Add([.. outcomes.Select(o => o.JobId)]);
                        }
                        return ids;
                    },
                    ct
                )
            )
            .ToList();

        start.SetResult();
        var results = await Task.WhenAll(producers);
        return [.. results.SelectMany(r => r)];
    }

    private List<EnqueueJobRequest> Batch(int producer, int batch, Func<int, string>? lane) =>
        [
            .. Enumerable
                .Range(0, BatchSize)
                .Select(i => new EnqueueJobRequest(
                    TestNamespace,
                    "add-numbers",
                    JobPayload.Json(new AddNumbers(producer * 1_000_000 + batch * BatchSize + i, i)),
                    Lane: lane?.Invoke(i)
                )),
        ];

    private async Task<Dictionary<long, JobStateEntity>> StatusesAsync(CancellationToken ct)
    {
        var namespaceId = Runtime.RegisteredNamespaceIds[TestNamespace];
        var rows = await Db.From<JobStateEntity>().Where(r => r.NamespaceId == namespaceId).ToListAsync(ct);
        return rows.ToDictionary(r => r.Id);
    }
}
