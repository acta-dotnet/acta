using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Execution;

/// <summary>
/// Conformance for the claim's batch cap and the empty-claim sentinel. A single claim tick returns up to
/// the rows it asks for, one per free executor in the worker loop, and the loop hands every claimed row to
/// its executors so a backlog still drains cleanly. An empty claim returns exactly one horizon sentinel
/// instead: the routine's clock and the earliest Ready row's effective run time - due-now rows
/// included, so a claim that found due work it could not take reports a horizon at/before now rather
/// than "nothing scheduled". System jobs are disabled so the namespace's only Ready rows are the
/// enqueued ones.
/// <para>The same tick carries the rolling-deploy exclusion: a claim given a set of definition ids
/// skips their rows in both halves of the routine, the candidate scan and the empty-claim horizon, so
/// a worker whose only due work is excluded sleeps on the horizon instead of retrying at the
/// anti-spin floor.</para>
/// <para>A claim given an instant, the worker's watermark, starts its scan there: a row due before it waits for a
/// claim from the head.</para>
/// </summary>
[ConformanceSpec(
    "claim-jobs.size-cap",
    "Claim caps the batch, reports the horizon, honors exclusions and its watermark",
    Area = "Claim",
    Contract = "A claim takes up to the rows it asks for, none due before its watermark, an empty one returns one horizon sentinel, and excluded rows are invisible to both."
)]
[Deploys("add-numbers", "failures-audit-probe")]
public sealed class ClaimJobsSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<ClaimJobsSpec>>
{
    private const int Batch = 5;

    /// <summary>
    /// A schema of its own, so no other spec's lock hides a row from a claim: the batch cap and the priority order are
    /// judged on one claim, where a repeat after a short or misordered claim would also absorb a claim that is wrong.
    /// </summary>
    protected override bool OwnSchema => true;

    protected override void ConfigureServices(IServiceCollection services, string testNamespace)
    {
        base.ConfigureServices(services, testNamespace);
        services.Configure<JobsOptions>(o =>
        {
            o.MaxConcurrentExecutors = Batch;
            o.Advanced.RunSystemJobs = false;
        });
    }

    [Fact(DisplayName = "A single claim is capped at the batch size and a non-empty claim carries no horizon")]
    public async Task A_single_claim_returns_up_to_the_batch_size()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        _ = Services.GetRequiredService<ISqlDialect>();
        var leaseTtl = Services.GetRequiredService<IOptions<JobsOptions>>().Value.Advanced.LeaseTtlSeconds;
        var workerId = await WorkerIdAsync(Db, ns, ct);

        // Enqueue a surplus so the claim is capped by the batch size, not by the number of Ready rows.
        var payload = JobPayload.Json(new AddNumbers(2, 3));
        for (var i = 0; i < Batch * 3; i++)
        {
            await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", payload), ct);
        }

        var claimed = await Services
            .GetRequiredService<ExecutionOperations>()
            .ClaimJobsAsync(new ClaimOptions(ns, workerId, MaxBatch: Batch), leaseTtl, ct);

        Assert.Equal(Batch, claimed.Jobs.Count);
        Assert.Null(claimed.Horizon);
    }

    [Fact(DisplayName = "A drained sentinel reports no due work and a delayed row bounds the horizon")]
    public async Task An_empty_claim_reports_the_horizon_sentinel()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, dialect, leaseTtl, ns, workerId) = await ClaimDepsAsync(ct);

        // Phase 1 - drain every claimable row (the namespace always carries the recurring-ping slot,
        // and earlier facts may leave due-now rows): claimed rows leave Ready, so what remains is
        // future-dated only. A due-at/before-now horizon on an empty claim is the documented
        // transient (a due row READPAST-skipped under a sibling's lock), so the re-read ticks past it.
        while (true)
        {
            var drained = await SpecWaits.RepeatUntilAsync(
                () =>
                    Services
                        .GetRequiredService<ExecutionOperations>()
                        .ClaimJobsAsync(new ClaimOptions(ns, workerId, MaxBatch: 64), leaseTtl, ct),
                r => r.Jobs.Count > 0 || r.Horizon is not { NextReadyAtUtc: { } due, DbNowUtc: var now } || due > now,
                ct
            );
            if (drained.Jobs.Count == 0)
            {
                // Phase 2 - the empty claim carries exactly one sentinel: a real clock reading and a
                // next-ready time that is absent or ahead of it (nothing left is due).
                var horizon = Assert.NotNull(drained.Horizon);
                Assert.NotEqual(default, horizon.DbNowUtc);
                if (horizon.NextReadyAtUtc is { } remaining)
                {
                    Assert.True(
                        remaining > horizon.DbNowUtc,
                        $"post-drain next_ready {remaining:O} should be ahead of db_now {horizon.DbNowUtc:O}."
                    );
                }
                break;
            }
            Assert.Null(drained.Horizon);
        }

        // Phase 3 - a delayed row becomes (or bounds) the horizon: the reported next-ready time is
        // ahead of db_now and no further out than the row we just planted.
        var dbNow = await Services.GetRequiredService<IActaClock>().GetUtcNowAsync(ct);
        var dueAt = dbNow.AddMinutes(2);
        await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3)), NextRunAtUtc: dueAt),
            ct
        );

        var delayed = await SpecWaits.RepeatUntilAsync(
            () =>
                Services
                    .GetRequiredService<ExecutionOperations>()
                    .ClaimJobsAsync(new ClaimOptions(ns, workerId, MaxBatch: Batch), leaseTtl, ct),
            r => r.Horizon?.NextReadyAtUtc is { } seen && seen <= dueAt.AddMinutes(1),
            ct
        );
        Assert.Empty(delayed.Jobs);
        var delayedHorizon = Assert.NotNull(delayed.Horizon);
        var nextReady = Assert.NotNull(delayedHorizon.NextReadyAtUtc);
        Assert.True(
            nextReady > delayedHorizon.DbNowUtc,
            $"next_ready {nextReady:O} should be ahead of db_now {delayedHorizon.DbNowUtc:O}."
        );
        Assert.True(nextReady <= dueAt.AddMinutes(1), $"next_ready {nextReady:O} should be bounded by the planted row's {dueAt:O}.");
    }

    [Fact(
        DisplayName = "An excluded definition is skipped while the rest of the namespace claims in priority order, and an empty set claims it again"
    )]
    public async Task An_excluded_definition_is_skipped_and_the_rest_claims_in_priority_order()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, _, leaseTtl, ns, workerId) = await ClaimDepsAsync(ct);
        var excludedDefinitionId = DefinitionId(ExcludedJob);

        // Explicit past due instants keep cross-node clock skew from hiding the High row behind now(), while keeping
        // High both enqueued after and due after Normal so only priority puts it first.
        var dbNow = await Services.GetRequiredService<IActaClock>().GetUtcNowAsync(ct);
        var excludedJobs = new List<long>();
        for (var i = 0; i < 3; i++)
        {
            excludedJobs.Add((await EnqueueExcludedAsync(ct, dbNow.AddMinutes(-2))).JobId);
        }
        var normal = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, SupportedJob, JobPayload.None, NextRunAtUtc: dbNow.AddMinutes(-2)),
            ct
        );
        var high = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(
                TestNamespace,
                SupportedJob,
                JobPayload.None,
                Priority: JobPriorityCode.High,
                NextRunAtUtc: dbNow.AddMinutes(-1)
            ),
            ct
        );

        // On CockroachDB parallel commits resolve write intents asynchronously, so a SKIP LOCKED claim can skip the
        // just-committed High row and take Normal instead. Wait for a non-mutating SKIP LOCKED probe on the High band
        // to see the row before judging the single-row priority claim.
        if (Db.Provider == DbProvider.Postgres && IntegrationConfig.PostgresServer == PgServer.CockroachDb)
        {
            await SpecWaits.RepeatUntilAsync(
                async () =>
                {
                    await using var conn = await Db.OpenConnectionAsync(ct);
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText =
                        $"SELECT r.job_id FROM {Db.Qualify("jobs_state")} r "
                        + $"WHERE r.namespace_id = {ns} AND r.job_priority_code = {(int)JobPriorityCode.High} "
                        + "AND r.job_status_code IN (10, 20) AND r.next_run_at_utc IS NOT NULL AND r.next_run_at_utc <= now() "
                        + "ORDER BY r.next_run_at_utc ASC, r.job_id ASC LIMIT 1 FOR SHARE SKIP LOCKED";
                    return await cmd.ExecuteScalarAsync(ct) is long seen && seen == high.JobId;
                },
                ready => ready,
                ct
            );
        }

        // The exclusion narrows the candidate set and nothing else: a one-row claim still takes the
        // last-enqueued High row ahead of the Normal one it was enqueued after.
        var execution = Services.GetRequiredService<ExecutionOperations>();
        var filtered = new ClaimOptions(ns, workerId, MaxBatch: 1, ExcludedDefinitionIds: [excludedDefinitionId]);
        var firstFiltered = await execution.ClaimJobsAsync(filtered, leaseTtl, ct);

        Assert.Equal(high.JobId, Assert.Single(firstFiltered.Jobs).JobId);

        var restFiltered = await SpecWaits.RepeatUntilAsync(
            () => execution.ClaimJobsAsync(filtered with { MaxBatch = Batch }, leaseTtl, ct),
            answer => answer.Jobs.Count > 0,
            ct
        );

        Assert.Equal(normal.JobId, Assert.Single(restFiltered.Jobs).JobId);
        Assert.DoesNotContain(excludedDefinitionId, restFiltered.Jobs.Select(j => j.DefinitionId));

        // Same rows, no filter: the excluded definition was never unclaimable, only invisible to a
        // worker that asked not to see it.
        var unfiltered = await ClaimIdsUntilAsync(
            () => execution.ClaimJobsAsync(new ClaimOptions(ns, workerId, MaxBatch: Batch), leaseTtl, ct),
            excludedJobs,
            ct
        );

        Assert.Equal(excludedJobs.Order(), unfiltered.Order());
    }

    [Fact(
        DisplayName = "An empty claim's horizon skips excluded rows: a supported row bounds it, and an all-excluded namespace reports none"
    )]
    public async Task An_empty_claims_horizon_ignores_excluded_rows()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, _, leaseTtl, ns, workerId) = await ClaimDepsAsync(ct);
        var excludedDefinitionId = DefinitionId(ExcludedJob);

        // Overdue rows of the excluded definition: without the horizon term these would report a
        // due-now instant, which the loop reads as "retry at the floor" - the spin this prevents.
        await EnqueueExcludedAsync(ct);
        await EnqueueExcludedAsync(ct);
        var dbNow = await Services.GetRequiredService<IActaClock>().GetUtcNowAsync(ct);
        var dueAt = dbNow.AddMinutes(2);
        await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, SupportedJob, JobPayload.None, NextRunAtUtc: dueAt), ct);

        var bounded = await SpecWaits.RepeatUntilAsync(
            () =>
                Services
                    .GetRequiredService<ExecutionOperations>()
                    .ClaimJobsAsync(
                        new ClaimOptions(ns, workerId, MaxBatch: Batch, ExcludedDefinitionIds: [excludedDefinitionId]),
                        leaseTtl,
                        ct
                    ),
            r => r.Horizon?.NextReadyAtUtc is { } seen && seen <= dueAt.AddMinutes(1),
            ct
        );
        Assert.Empty(bounded.Jobs);
        var boundedHorizon = Assert.NotNull(bounded.Horizon);
        var nextReady = Assert.NotNull(boundedHorizon.NextReadyAtUtc);
        Assert.True(
            nextReady > boundedHorizon.DbNowUtc,
            $"next_ready {nextReady:O} should be ahead of db_now {boundedHorizon.DbNowUtc:O}."
        );
        Assert.True(nextReady <= dueAt.AddMinutes(1), $"next_ready {nextReady:O} should be bounded by the supported row's {dueAt:O}.");

        // Exclude every definition the namespace holds waiting rows for (the manifest's parked schedule
        // slots included): nothing is left for this worker, and the sentinel says so with a NULL rather
        // than an instant it would sleep to for no reason.
        var allWaiting = await WaitingDefinitionIdsAsync(ns, ct);
        var silent = await Services
            .GetRequiredService<ExecutionOperations>()
            .ClaimJobsAsync(new ClaimOptions(ns, workerId, MaxBatch: Batch, ExcludedDefinitionIds: allWaiting), leaseTtl, ct);

        Assert.Empty(silent.Jobs);
        Assert.Null(Assert.NotNull(silent.Horizon).NextReadyAtUtc);
    }

    [Fact(DisplayName = "A claim from an instant skips rows due before it, and a claim from the head takes them")]
    public async Task A_claim_from_an_instant_skips_rows_due_before_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, _, leaseTtl, ns, workerId) = await ClaimDepsAsync(ct);
        var execution = Services.GetRequiredService<ExecutionOperations>();
        var dbNow = await Services.GetRequiredService<IActaClock>().GetUtcNowAsync(ct);
        var earlier = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, SupportedJob, JobPayload.None, NextRunAtUtc: dbNow.AddMinutes(-2)),
            ct
        );
        var later = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, SupportedJob, JobPayload.None, NextRunAtUtc: dbNow.AddMinutes(-1)),
            ct
        );

        var fromBetween = await ClaimIdsUntilAsync(
            () => execution.ClaimJobsAsync(new ClaimOptions(ns, workerId, MaxBatch: 64, ClaimFromUtc: dbNow.AddSeconds(-90)), leaseTtl, ct),
            [later.JobId],
            ct
        );
        Assert.Contains(later.JobId, fromBetween);
        Assert.DoesNotContain(earlier.JobId, fromBetween);

        var fromHead = await ClaimIdsUntilAsync(
            () => execution.ClaimJobsAsync(new ClaimOptions(ns, workerId, MaxBatch: 64), leaseTtl, ct),
            [earlier.JobId],
            ct
        );
        Assert.Contains(earlier.JobId, fromHead);
    }

    [Fact(DisplayName = "A claim from the head takes a row due before 1970")]
    public async Task A_claim_from_the_head_takes_a_row_due_before_1970()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, _, leaseTtl, ns, workerId) = await ClaimDepsAsync(ct);
        // SQLite stores an instant as epoch milliseconds, so this one is negative there.
        var dueAt = new DateTime(1960, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var early = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, SupportedJob, JobPayload.None, NextRunAtUtc: dueAt), ct);

        var fromHead = await ClaimIdsUntilAsync(
            () =>
                Services
                    .GetRequiredService<ExecutionOperations>()
                    .ClaimJobsAsync(new ClaimOptions(ns, workerId, MaxBatch: 64), leaseTtl, ct),
            [early.JobId],
            ct
        );
        Assert.Contains(early.JobId, fromHead);
    }

    /// <summary>
    /// Claims until the reads have taken every job in <paramref name="wanted"/>, because a sibling's lock can hide a row
    /// from one read, and returns every job id the reads claimed.
    /// </summary>
    private static async Task<HashSet<long>> ClaimIdsUntilAsync(
        Func<Task<ClaimJobsResponse>> claim,
        IReadOnlyCollection<long> wanted,
        CancellationToken ct
    )
    {
        var ids = new HashSet<long>();
        await SpecWaits.RepeatUntilAsync(
            async () =>
            {
                ids.UnionWith((await claim()).Jobs.Select(j => j.JobId));
                return ids.IsSupersetOf(wanted);
            },
            done => done,
            ct
        );
        return ids;
    }

    private const string ExcludedJob = "add-numbers";

    private const string SupportedJob = "failures-audit-probe";

    private async Task<EnqueueJobResponse> EnqueueExcludedAsync(CancellationToken ct, DateTime? nextRunAtUtc = null) =>
        await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, ExcludedJob, JobPayload.Json(new AddNumbers(2, 3)), NextRunAtUtc: nextRunAtUtc),
            ct
        );

    private int DefinitionId(string jobName) =>
        Runtime.TryGetDefinitionId(jobName, out var id)
            ? id
            : throw new InvalidOperationException($"'{jobName}' is not registered in the test namespace.");

    /// <summary>
    /// Every definition the namespace currently holds a claimable-or-waiting jobs_state row for: what a
    /// caller must exclude for the horizon to have nothing left to report.
    /// </summary>
    private async Task<int[]> WaitingDefinitionIdsAsync(int namespaceId, CancellationToken ct)
    {
        var states = await Db.From<JobStateEntity>().Where(r => r.NamespaceId == namespaceId).ToListAsync(ct);
        var waiting = states
            .Where(r => r.Status == JobStatusCode.Ready || (r.Status == JobStatusCode.Suspended && r.NextRunAtUtc is not null))
            .Select(r => r.Id)
            .ToHashSet();
        var jobs = await Db.From<JobEntity>().Where(j => j.NamespaceId == namespaceId).ToListAsync(ct);
        return [.. jobs.Where(j => waiting.Contains(j.Id)).Select(j => j.DefinitionId).Distinct()];
    }

    private async Task<(IDbSession Db, ISqlDialect Dialect, int LeaseTtl, int Ns, int WorkerId)> ClaimDepsAsync(CancellationToken ct)
    {
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var dialect = Services.GetRequiredService<ISqlDialect>();
        var leaseTtl = Services.GetRequiredService<IOptions<JobsOptions>>().Value.Advanced.LeaseTtlSeconds;
        var workerId = await WorkerIdAsync(Db, ns, ct);
        return (Db, dialect, leaseTtl, ns, workerId);
    }

    [Fact(DisplayName = "The loop drains the whole backlog to Succeeded")]
    public async Task Batched_loop_drains_the_backlog()
    {
        var ct = TestContext.Current.CancellationToken;
        var payload = JobPayload.Json(new AddNumbers(2, 3));

        var ids = new long[Batch * 2];
        for (var i = 0; i < ids.Length; i++)
        {
            var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", payload), ct);
            ids[i] = enqueued.JobId;
        }

        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var loop = Runtime.RunLoopAsync(loopCts.Token);

        var deadline = DateTime.UtcNow + SpecWaits.Converge;
        while (DateTime.UtcNow < deadline)
        {
            var done = 0;
            foreach (var id in ids)
            {
                if (await Services.GetRequiredService<GetJobStatusHandler>().ReadAsync(id, ct) == JobStatusCode.Succeeded)
                {
                    done++;
                }
            }
            if (done == ids.Length)
            {
                break;
            }
            await Task.Delay(50, ct);
        }

        await loopCts.CancelAsync();
        await loop;

        foreach (var id in ids)
        {
            Assert.Equal(JobStatusCode.Succeeded, await Services.GetRequiredService<GetJobStatusHandler>().ReadAsync(id, ct));
        }
    }

    private static async Task<int> WorkerIdAsync(IDbSession session, int ns, CancellationToken ct)
    {
        var worker = await session.From<WorkerEntity>().Where(w => w.NamespaceId == ns).SingleOrDefaultAsync(ct);
        Assert.NotNull(worker);
        return worker!.Id;
    }
}
