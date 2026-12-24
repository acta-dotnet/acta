using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace Acta;

/// <summary>
/// The worker's one claim loop: it takes a permit for every free executor, claims that many rows straight to Executing,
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
    ActaMetrics? metrics = null
)
{
    private readonly TimeSpan _leaseRunway = InFlightJob.LeaseRunway(options);
    private readonly ActaLog.NonThrowingLogger _log = new(log);

    // The executors in use: a claim takes up to this many rows, less the ones in flight. A worker starts at its
    // effective minimum and AdjustExecutors moves it between that floor and MaxConcurrentExecutors.
    private int _executors = options.EffectiveMinConcurrentExecutors;

    // Permits to swallow as they come back, after the executors in use went down.
    private int _surplusPermits;

    // The window AdjustExecutors judges: when it began, the handlers finished by then, and whether every claim in it
    // came back full.
    private long _windowStart = Stopwatch.GetTimestamp();
    private long _finishedAtWindowStart;
    private bool _windowAllFull = true;

    // A doubling waiting for its verdict: the executors before it and the handlers they finished a second.
    private int _doubledFrom;
    private double _rateBeforeDoubling;

    // Whether this rush of work has been reported as holding every executor.
    private bool _allBusyLogged;

    // Windows left before the next doubling, and how many the next doubling taken back waits.
    private int _waitWindows;
    private int _retryWindows = FirstRetryWindows;

    private static readonly long AdjustWindowTicks = Stopwatch.Frequency * 2;
    private const int FirstRetryWindows = 5;
    private const int MaxRetryWindows = 160;
    private const double KeptGain = 1.2;

    // A row stamped due before a concurrent claim but committed after it lands behind that claim's watermark; the
    // margin keeps such rows in reach, and the next claim from the head reaches the rest.
    private static readonly TimeSpan WatermarkMargin = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan MinHeadClaimInterval = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan MaxHeadClaimInterval = TimeSpan.FromSeconds(1);

    /// <summary>The executors in use now.</summary>
    internal int Executors => _executors;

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
                    $"{_executors} of at most {options.MaxConcurrentExecutors} executors, "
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
                    await WaitForExecutorAsync(ns, stop.Token);
                    if (_surplusPermits > 0)
                    {
                        _surplusPermits--;
                        continue;
                    }

                    permits = TakeFreePermits(1);
                    if (permits < _executors && registry.Claimed.Reader.Count > 0)
                    {
                        // Executors are still picking up the last claim's jobs: let them run first, so the permits that
                        // come back together make one claim instead of several small ones.
                        await Task.Yield();
                        permits = TakeFreePermits(permits);
                    }
                    var asked = permits;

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
                    var claimEnd = Stopwatch.GetTimestamp();
                    var claimTook = Stopwatch.GetElapsedTime(claimedAt, claimEnd);
                    var runway = _leaseRunway - claimTook;
                    var count = result.Jobs.Count;
                    for (var i = 0; i < count; i++)
                    {
                        var entry = new InFlightJob(result.Jobs[i], runway, hostCt, holdsPermit: true);
                        registry.TryAdd(entry);
                        permits--;
                        registry.Claimed.Writer.TryWrite(entry);
                    }

                    AdjustExecutors(fullClaim: count == asked && !drainCt.IsCancellationRequested, claimEnd);

                    // Recorded last: a listener runs inline, and a slow one would hold the jobs back and count the
                    // handlers that finish meanwhile into the rate the executors are sized by.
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
                    if (
                        _executors > options.EffectiveMinConcurrentExecutors
                        && registry.Count() * 2 < options.EffectiveMinConcurrentExecutors
                    )
                    {
                        // The rush that raised the executors is over; a doubling still waiting for its verdict gets none.
                        _doubledFrom = 0;
                        SetExecutors(options.EffectiveMinConcurrentExecutors, LogLevel.Debug, "the worker ran out of work");
                    }
                    // A claim from a watermark sought no band below its band and no row due before its instant, and
                    // the horizon reads every band from its head: a horizon already due shows a row that claim did not
                    // take, so the claim from the head follows at once instead of the idle wait.
                    if (fromWatermark && result.Horizon is { NextReadyAtUtc: { } nextReady } horizon && nextReady <= horizon.DbNowUtc)
                    {
                        continue;
                    }
                    _allBusyLogged = false;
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

    /// <summary>
    /// Waits for a free executor. A worker below its most whose one wait outlasts <see cref="BusyNotice"/> has had none
    /// free all that time, and <see cref="AdjustExecutors"/> cannot add any, since it judges only after a claim: the
    /// worker says so once, until it next finds nothing to claim.
    /// </summary>
    private async ValueTask WaitForExecutorAsync(string ns, CancellationToken ct)
    {
        if (_executors < options.MaxConcurrentExecutors && !_allBusyLogged)
        {
            var notice = BusyNotice(options.ExecutorsBusyNotice, registry.HandlerEmaTicks);
            if (await registry.Permits.WaitAsync(notice, ct))
            {
                return;
            }

            _allBusyLogged = true;
            if (_log.IsEnabled(LogLevel.Warning))
            {
                var detail = $"{_executors} of at most {options.MaxConcurrentExecutors} executors";
                ActaLog.WorkerExecutorsAllBusy(_log, ns, (long)notice.TotalMilliseconds, detail);
            }
        }

        await registry.Permits.WaitAsync(ct);
    }

    /// <summary>
    /// How long a wait for a free executor lasts before the worker says so: <paramref name="floor"/>, or two handler
    /// runs when that is longer, and never more than a semaphore waits.
    /// </summary>
    internal static TimeSpan BusyNotice(TimeSpan floor, long handlerEmaTicks) =>
        TimeSpan.FromMilliseconds(
            Math.Clamp(Stopwatch.GetElapsedTime(0, handlerEmaTicks * 2).TotalMilliseconds, floor.TotalMilliseconds, int.MaxValue)
        );

    /// <summary>
    /// Moves the executors in use between the worker's initial count and its most, after each claim. Once a window has
    /// passed, two seconds or two handler runs when that is longer, in which every claim came back full, the executors
    /// double. A doubling that did not finish a fifth more handlers a second is taken back at the next window: the
    /// limit is elsewhere, in the database, its pool or the processors. The next doubling then waits five windows, and
    /// twice as many after each one taken back in a row.
    /// </summary>
    internal void AdjustExecutors(bool fullClaim, long now)
    {
        _windowAllFull &= fullClaim;
        var window = Math.Max(AdjustWindowTicks, registry.HandlerEmaTicks * 2);
        if (now - _windowStart < window)
        {
            return;
        }

        var finished = registry.HandlersFinished;
        var rate = (finished - _finishedAtWindowStart) * (double)Stopwatch.Frequency / (now - _windowStart);
        var doubledFrom = _doubledFrom;
        _doubledFrom = 0;
        if (doubledFrom > 0 && _windowAllFull && rate < _rateBeforeDoubling * KeptGain)
        {
            _waitWindows = _retryWindows;
            _retryWindows = Math.Min(_retryWindows * 2, MaxRetryWindows);
            SetExecutors(doubledFrom, LogLevel.Information, "twice the executors did not finish a fifth more handlers a second");
        }
        else
        {
            if (doubledFrom > 0 && _windowAllFull)
            {
                _retryWindows = FirstRetryWindows;
            }
            _waitWindows = Math.Max(0, _waitWindows - 1);
            if (_waitWindows == 0 && _windowAllFull && _executors < options.MaxConcurrentExecutors)
            {
                _doubledFrom = _executors;
                _rateBeforeDoubling = rate;
                SetExecutors(Math.Min(_executors * 2, options.MaxConcurrentExecutors), LogLevel.Debug, "every claim came back full");
            }
        }

        _windowStart = now;
        _finishedAtWindowStart = finished;
        _windowAllFull = true;
    }

    /// <summary>Changes the executors in use: a step up releases its permits at once, a step down swallows them as they come back.</summary>
    private void SetExecutors(int executors, LogLevel level, string why)
    {
        if (_log.IsEnabled(level))
        {
            var detail = $"{_executors} to {executors} of at most {options.MaxConcurrentExecutors}: {why}";
            ActaLog.WorkerExecutorsChanged(_log, level, context.WorkerRegistration.NamespaceName, detail);
        }

        _surplusPermits += _executors - executors;
        _executors = executors;
        if (_surplusPermits < 0)
        {
            registry.Permits.Release(-_surplusPermits);
            _surplusPermits = 0;
        }
    }

    /// <summary>Takes every permit immediately available up to <see cref="_executors"/> without yielding.</summary>
    private int TakeFreePermits(int permits)
    {
        // Never cancelled mid-count: a permit taken here and lost to a throw would never be released.
        while (permits < _executors && registry.Permits.Wait(0, CancellationToken.None))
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
