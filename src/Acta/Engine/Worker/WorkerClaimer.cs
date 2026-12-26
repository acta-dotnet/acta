using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace Acta;

/// <summary>
/// The worker's one claim loop: it takes a permit for every free executor, up to the most rows its provider claims at
/// once, claims that many rows straight to Executing,
/// and hands each to the executors through the registry's <c>Claimed</c> channel, which holds every permit so the
/// hand-off never blocks. An empty claim sleeps until the claim horizon, cut short by a wakeup. While claims come
/// back full, each starts at the previous one's watermark instead of each band's head, and from the head again at
/// least once a second, or at once after an empty one whose horizon is due (docs/sql-internals.md, "Claim watermark").
/// </summary>
internal sealed class WorkerClaimer(
    ExecutionOperations execution,
    JobsOptions options,
    WorkerContext context,
    InFlightJobRegistry registry,
    IWorkerWakeup wakeup,
    ILogger log,
    ActaMetrics? metrics = null,
    int maxClaim = int.MaxValue
)
{
    /// <summary>
    /// The most rows one claim takes on SQLite, and so the most permits the loop takes for one. A claim there costs more
    /// a row the more rows it takes, so a worker with more free executors claims again at once.
    /// </summary>
    internal const int SqliteMaxClaim = 64;

    private readonly TimeSpan _leaseRunway = InFlightJob.LeaseRunway(options);
    private readonly ActaLog.NonThrowingLogger _log = new(log);

    // A row stamped due before a concurrent claim but committed after it lands behind that claim's watermark; the
    // margin keeps such rows in reach, and the next claim from the head reaches the rest.
    private static readonly TimeSpan WatermarkMargin = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan MinHeadClaimInterval = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan MaxHeadClaimInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Claims until <paramref name="drainCt"/> or <paramref name="hostCt"/> ends a wait. The claim itself runs on
    /// <paramref name="hostCt"/>, so a drain never abandons the rows a committed claim took: they are handed off before
    /// the loop ends and completes the channel.
    /// </summary>
    public async Task RunAsync(CancellationToken hostCt, CancellationToken drainCt)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(hostCt, drainCt);
        try
        {
            var ns = context.WorkerRegistration.NamespaceName;
            var nsChannel = WorkerWakeupChannel.WorkerNamespace(ns);
            var (namespaceId, workerId) = context.Worker;
            (DateTime FromUtc, JobPriority Band)? claimFrom = null;
            var headClaimedAt = Stopwatch.GetTimestamp();
            var headClaimInterval = MinHeadClaimInterval;
            if (_log.IsEnabled(LogLevel.Information))
            {
                var detail =
                    $"{options.MaxConcurrentExecutors} executors, "
                    + $"safety poll {(long)options.Advanced.SafetyPollInterval.TotalMilliseconds}ms, "
                    + $"poll floor {(long)options.MinPollFloor.TotalMilliseconds}ms";
                ActaLog.WorkerStarted(_log, ns, detail);
            }
            while (!stop.IsCancellationRequested)
            {
                var permits = 0;
                var failed = false;
                var fromWatermark = false;
                ClaimJobsResponse? result = null;
                try
                {
                    await registry.Permits.WaitAsync(stop.Token);
                    permits = TakeFreePermits(1);
                    // Handlers that end together give their permits back one after another: yield while more keep
                    // coming, so they make one claim, not a small one and the rest a round trip later.
                    int before;
                    do
                    {
                        before = permits;
                        await Task.Yield();
                        permits = TakeFreePermits(permits);
                    } while (permits > before);

                    // A drain or a stop that came while the permits gathered: the worker claims nothing more.
                    if (stop.IsCancellationRequested)
                    {
                        continue;
                    }

                    var claimedAt = Stopwatch.GetTimestamp();
                    var dropped = claimFrom;
                    if (ClaimsFromHead(claimFrom?.FromUtc, Stopwatch.GetElapsedTime(headClaimedAt, claimedAt), headClaimInterval))
                    {
                        claimFrom = null;
                        headClaimedAt = claimedAt;
                    }
                    fromWatermark = claimFrom is not null;
                    result = await execution.ClaimJobsAsync(
                        new ClaimOptions(
                            namespaceId,
                            workerId,
                            MaxBatch: permits,
                            ExcludedDefinitionIds: context.UnsupportedDefinitionIdsSnapshot,
                            ClaimFromUtc: claimFrom?.FromUtc,
                            ClaimFromPriority: claimFrom?.Band
                        ),
                        options.Advanced.LeaseTtlSeconds,
                        hostCt
                    );
                    if (claimFrom is null && dropped is { } watermark)
                    {
                        headClaimInterval = NextHeadClaimInterval(headClaimInterval, result.Jobs, watermark);
                    }
                    claimFrom = NextClaimFrom(result.Jobs, permits);
                    var claimTook = Stopwatch.GetElapsedTime(claimedAt);
                    var runway = _leaseRunway - claimTook;
                    var count = result.Jobs.Count;
                    for (var i = 0; i < count; i++)
                    {
                        var entry = new InFlightJob(result.Jobs[i], runway, hostCt, holdsPermit: true);
                        registry.TryAdd(entry);
                        permits--;
                        registry.Claimed.Writer.TryWrite(entry);
                    }

                    // Recorded after the hand-off: a listener runs inline, and a slow one would hold the jobs back.
                    metrics?.RecordClaimDuration(ns, fromWatermark, claimTook);
                    if (count > 0)
                    {
                        metrics?.RecordClaim(ns, "claimed", count);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
                {
                    failed = true;
                    // A failed claim backs off longer than the anti-spin floor, which is for deadline races.
                    ActaLog.ClaimIterationFailed(_log, ex, (long)options.Advanced.FailedPollBackoff.TotalMilliseconds);
                }
                finally
                {
                    if (permits > 0)
                    {
                        registry.Permits.Release(permits);
                    }
                }

                if (failed)
                {
                    await Task.Delay(options.Advanced.FailedPollBackoff, stop.Token);
                    continue;
                }

                if (result is { Jobs.Count: 0 })
                {
                    metrics?.RecordClaim(ns, "nothing-claimed");
                    // A claim from a watermark sought no band below its band and no row due before its instant, and
                    // the horizon reads every band from its head: a horizon already due shows a row that claim did not
                    // take, so the claim from the head follows at once instead of the idle wait.
                    if (fromWatermark && result.Horizon is { NextReadyAtUtc: { } nextReady } horizon && nextReady <= horizon.DbNowUtc)
                    {
                        continue;
                    }
                    var sleep = ComputeSleep(
                        result.Horizon,
                        options.Advanced.SafetyPollInterval,
                        options.MinPollFloor,
                        options.ClaimIdleJitterMax,
                        JobsOptions.SafetyPollJitter
                    );
                    var wait = await wakeup.WaitAsync(nsChannel, sleep, stop.Token);
                    metrics?.RecordWakeupWait(ns, WorkerWakeupPublisher.WaitResultTag(wait));
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // A drain or a stop ended a wait between claims.
        }
        finally
        {
            registry.Claimed.Writer.TryComplete();
        }
    }

    /// <summary>Takes every permit immediately available, up to the most one claim takes, without yielding.</summary>
    private int TakeFreePermits(int permits)
    {
        // Never cancelled mid-count: a permit taken here and lost to a throw would never be released.
        while (permits < maxClaim && registry.Permits.Wait(0, CancellationToken.None))
        {
            permits++;
        }
        return permits;
    }

    /// <summary>
    /// Whether a claim seeks each band from its head: the claim before it left no watermark, or
    /// <paramref name="interval"/> has passed since the last claim from the head.
    /// </summary>
    internal static bool ClaimsFromHead(DateTime? claimFrom, TimeSpan sinceHeadClaim, TimeSpan interval) =>
        claimFrom is null || sinceHeadClaim >= interval;

    /// <summary>
    /// The interval before the next claim from the head, after one that dropped <paramref name="watermark"/>: the
    /// shortest again when it took a row out of the watermark's reach, in a band below its band or due before its
    /// instant, otherwise twice the last, up to the longest. Only such a row needs a claim from the head, and each one
    /// walks every entry that the claims before it removed, so a backlog with no such row is drained with few.
    /// </summary>
    internal static TimeSpan NextHeadClaimInterval(
        TimeSpan interval,
        IReadOnlyList<ClaimedJob> claimed,
        (DateTime FromUtc, JobPriority Band) watermark
    )
    {
        foreach (var job in claimed)
        {
            if (job.Priority < watermark.Band || job.NextRunAtUtc < watermark.FromUtc)
            {
                return MinHeadClaimInterval;
            }
        }
        var doubled = interval + interval;
        return doubled < MaxHeadClaimInterval ? doubled : MaxHeadClaimInterval;
    }

    /// <summary>
    /// Where the next claim starts: a full claim's lowest band, and the latest due instant among its rows in that band
    /// less the margin. The next claim seeks that band and the bands above it from that instant, and no band below,
    /// which this claim never reached: a row there waits for a claim from the head, which takes each band's oldest
    /// first. A short claim found nothing more due where it sought, so the next claim seeks each band from its head
    /// and a late commit waits for nothing. A latest instant within the margin of DateTime.MinValue starts at the head too: no
    /// instant lies a margin before it.
    /// </summary>
    internal static (DateTime FromUtc, JobPriority Band)? NextClaimFrom(IReadOnlyList<ClaimedJob> claimed, int asked)
    {
        if (claimed.Count == 0 || claimed.Count < asked)
        {
            return null;
        }

        var band = claimed[0].Priority;
        DateTime? latest = null;
        foreach (var job in claimed)
        {
            if (job.Priority < band)
            {
                band = job.Priority;
                latest = null;
            }
            if (job.Priority == band && job.NextRunAtUtc is { } due && (latest is null || due > latest))
            {
                latest = due;
            }
        }
        return latest?.Ticks >= WatermarkMargin.Ticks ? (latest.Value - WatermarkMargin, band) : null;
    }

    /// <summary>
    /// The idle sleep: how long an empty-handed claim loop waits before the next claim, bounded below by the anti-spin
    /// floor and above by the safety poll. Both horizon instants are DB-sourced, so their difference is a valid duration
    /// with no host-clock assumption. Jitter staggers N workers holding the same deadline; the cap is applied AFTER
    /// jitter so SafetyPollInterval remains the hard upper bound on idle sleep. With nothing due before the safety poll,
    /// the sleep is that poll less a random share of it, at most <paramref name="safetyPollJitter"/>; the schedule
    /// admitter passes none and sleeps the whole of it.
    /// </summary>
    internal static TimeSpan ComputeSleep(
        ClaimHorizon? horizon,
        TimeSpan safetyPoll,
        TimeSpan floor,
        TimeSpan jitterMax,
        double safetyPollJitter = 0
    )
    {
        if (horizon is not { NextReadyAtUtc: { } nextReady } h)
        {
            // No Ready rows at all (or a degenerate empty result); nothing to time against.
            return DrawSafetyPoll(safetyPoll, floor, safetyPollJitter);
        }

        var untilDue = nextReady - h.DbNowUtc;
        if (untilDue <= TimeSpan.Zero)
        {
            // Due rows exist but were transiently locked away (SKIP-LOCKED race); quick retry.
            return floor;
        }

        var baseDelay = untilDue < floor ? floor : untilDue;
        if (baseDelay >= safetyPoll)
        {
            return DrawSafetyPoll(safetyPoll, floor, safetyPollJitter);
        }

        var jitterTicks = jitterMax > TimeSpan.Zero ? DrawJitterTicks(jitterMax.Ticks) : 0;
        var jittered = baseDelay + TimeSpan.FromTicks(jitterTicks);
        return jittered > safetyPoll ? safetyPoll : jittered;
    }

    private static TimeSpan DrawSafetyPoll(TimeSpan safetyPoll, TimeSpan floor, double jitter)
    {
        var drawn = safetyPoll - TimeSpan.FromTicks(DrawJitterTicks((long)(safetyPoll.Ticks * jitter)));
        return drawn < floor ? floor : drawn;
    }

    private static long DrawJitterTicks(long maxInclusive)
    {
        if (maxInclusive < int.MaxValue)
        {
            return RandomNumberGenerator.GetInt32((int)maxInclusive + 1);
        }

        var maxMs = (int)Math.Min(maxInclusive / TimeSpan.TicksPerMillisecond, int.MaxValue - 1);
        return (long)RandomNumberGenerator.GetInt32(maxMs + 1) * TimeSpan.TicksPerMillisecond;
    }
}
