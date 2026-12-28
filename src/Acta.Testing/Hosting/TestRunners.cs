using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;

namespace Acta.Testing;

/// <summary>
/// Test-only drive helpers that claim a specific job by id and retry briefly on transient READPAST misses,
/// stopping early once the attached probe reports the row is no longer claimable (not Ready and not a
/// bounded Suspended wait) so unclaimable jobs return <see cref="RunOnceStatus.NothingClaimed"/> promptly.
/// </summary>
internal static class TestRunners
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);

    // The answer changes only when the claim itself succeeds, which the loop already sees, so the
    // status is read at most this often rather than on every empty claim.
    private static readonly TimeSpan ProbeEvery = TimeSpan.FromMilliseconds(500);

    private static readonly ConditionalWeakTable<WorkerRuntime, Func<long, CancellationToken, ValueTask<bool>>> s_probes = new();

    /// <summary>
    /// Lets the run-once loop stop retrying an empty claim once the row can no longer be claimed. The probe reads the
    /// concrete database clock, which no test's clock fault wraps, so the probe never takes a fault meant for the engine.
    /// </summary>
    internal static void AttachClaimabilityProbe(this WorkerRuntime runtime, IServiceProvider services)
    {
        var jobs = services.GetRequiredService<IJobs>();
        var clock = services.GetRequiredService<ClockOperations>();
        s_probes.AddOrUpdate(runtime, (jobId, ct) => StillClaimableAsync(jobs, clock, jobId, ct));
    }

    /// <summary>
    /// Convenience overload taking the enqueue result directly: <c>Runtime.RunOnceAsync(enqueued, ct)</c>.
    /// </summary>
    internal static Task<RunOnceStatus> RunOnceAsync(this WorkerRuntime runtime, EnqueueJobResponse enqueued, CancellationToken ct) =>
        runtime.RunOnceAsync(enqueued.JobId, ct);

    /// <summary>
    /// Claim and run the specific job <paramref name="jobId"/> in this runtime's (single) namespace,
    /// retrying the by-id claim while it is transiently skipped. The deterministic "run my job" drive.
    /// Retries only NothingClaimed: any settled outcome ends the loop, including Bounced from a
    /// concurrency-key bounce, so a test that expects completion past a held key must tick again itself.
    /// </summary>
    internal static async Task<RunOnceStatus> RunOnceAsync(this WorkerRuntime runtime, long jobId, CancellationToken ct)
    {
        var jobNamespace = runtime.RegisteredNamespaceIds.Keys.Single();
        s_probes.TryGetValue(runtime, out var stillClaimable);
        // The budget covers the retries, not the first drive: a drive that repeats a failing start or
        // completion paces its own retry and can outlast the budget on a loaded box, and the row it leaves
        // Ready still deserves the re-claim this loop exists for.
        Stopwatch? elapsed = null;
        var lastProbe = -ProbeEvery;
        while (true)
        {
            var outcome = await runtime.RunOnceAsync(jobNamespace, jobId, ct);
            elapsed ??= Stopwatch.StartNew();
            if (outcome != RunOnceStatus.NothingClaimed || elapsed.Elapsed > Budget)
            {
                return outcome;
            }

            if (stillClaimable is not null && elapsed.Elapsed - lastProbe >= ProbeEvery)
            {
                lastProbe = elapsed.Elapsed;
                if (!await stillClaimable(jobId, ct))
                {
                    return outcome;
                }
            }

            await Task.Delay(25, ct);
        }
    }

    // Claimable now, not some day: a sleeping, backing-off or bounded-waiting job is due only at its next run, so a drive
    // of it answers NothingClaimed at once instead of waiting out the budget. The due instant is read against the database
    // clock the claim compares it with, not this host's clock or a test's IActaClock. A second of slack keeps a drive
    // retrying a row due within it, such as a one-second wait timeout.
    private static async ValueTask<bool> StillClaimableAsync(IJobs jobs, ClockOperations clock, long jobId, CancellationToken ct) =>
        await jobs.GetAsync(JobLookup.ById(jobId), ct) is { } job
        && (job.Status == JobStatus.Ready || (job.Status == JobStatus.Suspended && job.NextRunAtUtc is not null))
        && (job.NextRunAtUtc is not { } due || due <= (await clock.GetUtcNowAsync(ct)).AddSeconds(1));

    /// <summary>
    /// Convenience overload taking the enqueue result directly.
    /// </summary>
    internal static Task<IReadOnlyList<ClaimedJob>> ClaimJobAsync(
        this ExecutionOperations execution,
        int namespaceId,
        int workerId,
        int leaseTtlSeconds,
        EnqueueJobResponse enqueued,
        CancellationToken ct
    ) => execution.ClaimJobAsync(namespaceId, workerId, leaseTtlSeconds, enqueued.JobId, ct);

    /// <summary>
    /// Claim the specific job <paramref name="jobId"/> without running it, retrying while the claim is
    /// transiently skipped. For setups that need a claimed-but-not-run lease (heartbeat / reclaim).
    /// </summary>
    internal static async Task<IReadOnlyList<ClaimedJob>> ClaimJobAsync(
        this ExecutionOperations execution,
        int namespaceId,
        int workerId,
        int leaseTtlSeconds,
        long jobId,
        CancellationToken ct
    )
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            var claim = (
                await execution.ClaimJobAsync(new ClaimOptions(namespaceId, workerId, MaxBatch: 1), leaseTtlSeconds, jobId, ct)
            ).Jobs;
            if (claim.Count > 0 || elapsed.Elapsed > Budget)
            {
                return claim;
            }
            await Task.Delay(25, ct);
        }
    }
}
