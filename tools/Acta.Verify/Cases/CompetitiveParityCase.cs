using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;

namespace Acta.Verify;

/// <summary>Input for the competitive-parity benchmark job.</summary>
public sealed record ParityInput(int Ordinal, int WorkMs = 0);

/// <summary>
/// In-process monotonic timestamp recorder for the 40-slot competitive-parity protocol.
/// Captures exact handler-start and handler-return ticks alongside producer enqueue ticks so one trial
/// reports start latency, handler-return latency, and completion-write latency separately.
/// </summary>
public sealed class ParityRecorder
{
    public static readonly ParityRecorder Inactive = new();

    private long[]? _started;
    private long[]? _returned;

    public void Prepare(int count)
    {
        _started = new long[count];
        _returned = new long[count];
    }

    public void RecordStart(int ordinal)
    {
        if (_started is { } started && (uint)ordinal < (uint)started.Length)
        {
            Volatile.Write(ref started[ordinal], Stopwatch.GetTimestamp());
        }
    }

    public void RecordReturn(int ordinal)
    {
        if (_returned is { } returned && (uint)ordinal < (uint)returned.Length)
        {
            Volatile.Write(ref returned[ordinal], Stopwatch.GetTimestamp());
        }
    }

    public long Started(int ordinal) =>
        _started is { } started && (uint)ordinal < (uint)started.Length ? Volatile.Read(ref started[ordinal]) : 0;

    public long Returned(int ordinal) =>
        _returned is { } returned && (uint)ordinal < (uint)returned.Length ? Volatile.Read(ref returned[ordinal]) : 0;
}

/// <summary>Dedicated handler for the 40-slot competitive-parity benchmark (uses product-default job settings).</summary>
public sealed class ParityWorkHandler(ParityRecorder parity)
{
    [Job("parity-work", MaxAttempts = 4, Backoff = "1s..1s")]
    public async Task<string> Run(ParityInput input, CancellationToken ct)
    {
        parity.RecordStart(input.Ordinal);
        if (input.WorkMs > 0)
        {
            await Task.Delay(input.WorkMs, ct);
        }
        parity.RecordReturn(input.Ordinal);
        return "ok";
    }
}

/// <summary>
/// Standalone single-engine 40-executor throughput and latency benchmark for Acta:
/// (1) noop drain, (2) 10 ms simulated-work drain, (3) unpaced enqueue+execute, and
/// (4) paced arrival latency profiles reporting start, handler-return, and completion-write
/// p50/p95/p99 latencies measured from the scheduled arrival instant plus database footprint. The completion write is
/// stamped as its transaction begins, so its commit lands up to one write later.
/// Clean completion and drain decide the phase status; this scenario reports measurements rather than gating a floor.
/// </summary>
internal static class CompetitiveParityCase
{
    private const int DefaultExecutors = 40;
    private const int InProcessWorkerConnections = 64;
    private static readonly long BucketTicks = Stopwatch.Frequency / 100;

    public static string[] ExpectedPhases(Scenario scenario, string provider) =>
        [
            "drain-noop",
            "drain-10ms",
            "unpaced",
            .. scenario.Rates[provider].Select(rate => string.Create(CultureInfo.InvariantCulture, $"latency-{rate}")),
        ];

    public static async Task RunAsync(ScenarioRun run)
    {
        var executors = run.Scenario.Executors ?? DefaultExecutors;
        var noopJobs = run.Scenario.Jobs[run.Provider];
        var drain10msJobs = (int)run.Scenario.Setting("drain_10ms_jobs", run.Provider);
        var unpacedJobs = (int)run.Scenario.Setting("unpaced_jobs", run.Provider);
        var unpacedCalls = (int)run.Scenario.Setting("unpaced_calls", run.Provider);
        var latencySeconds = (int)run.Scenario.Setting("latency_seconds", run.Provider);
        var warmupSeconds = Math.Min(run.Plan.Suite.WarmupSeconds, 2);

        await run.Record(await RunDrainAsync(run, "drain-noop", noopJobs, workMs: 0, executors));
        await run.Record(await RunDrainAsync(run, "drain-10ms", drain10msJobs, workMs: 10, executors));
        await run.Record(await RunUnpacedAsync(run, unpacedJobs, unpacedCalls, executors));
        foreach (var rate in run.Scenario.Rates[run.Provider])
        {
            await run.Record(await RunPacedAsync(run, rate, warmupSeconds, latencySeconds, executors));
        }
    }

    private static async Task<CaseResult> RunDrainAsync(ScenarioRun run, string phase, int jobCount, int workMs, int executors)
    {
        var ct = run.Ct;
        var tag = $"{run.Provider}-{run.Scenario.Id}-{phase}";
        Console.WriteLine($"  START {tag} ({jobCount:N0} jobs, work={workMs}ms, executors={executors})");
        var state = run.Environment.Trial(run.Bundle.Resolve($"repro/state/{tag}"));
        using var pin = OwnedWorker.PinCurrentProcess();

        // Phase A: seed cohort before worker starts.
        using (
            var seeder = await RuntimeHost.StartAsync(
                state.Provider,
                state.EnqueueConnectionString(16),
                state.Schema,
                worker: false,
                migrate: true,
                ct
            )
        )
        {
            var jobs = seeder.Services.GetRequiredService<IJobs>();
            const int batchSize = 1000;
            for (var first = 0; first < jobCount; first += batchSize)
            {
                var size = Math.Min(batchSize, jobCount - first);
                var batch = new EnqueueJobRequest[size];
                for (var k = 0; k < size; k++)
                {
                    batch[k] = new EnqueueJobRequest(
                        "verify",
                        "parity-work",
                        JobPayload.Json(new ParityInput(first + k, workMs), WorkJson.Default.ParityInput)
                    );
                }
                await jobs.EnqueueJobsAsync(batch, ct);
            }
        }

        await state.CheckpointAsync(ct);
        var reader = new DurableReader(state);
        var systemJobIds = await reader.SystemJobIdsAsync(ct);
        var clock = await reader.ClockAsync(ct);
        var recorder = new ParityRecorder();
        recorder.Prepare(jobCount);

        var drainStart = Stopwatch.GetTimestamp();
        using var host = await RuntimeHost.StartAsync(
            state.Provider,
            state.EnqueueConnectionString(InProcessWorkerConnections),
            state.Schema,
            worker: true,
            migrate: false,
            ct,
            executors: executors,
            workerNamespace: "verify",
            parity: recorder
        );
        var workerStartupMs = Ms(Stopwatch.GetTimestamp() - drainStart);
        var drained = await run.Plan.TryDrainAsync(
            () => reader.RemainingCountAsync(systemJobIds, ct),
            left => run.Plan.Deadline(left, 0, state.DrainRate),
            drainStart,
            delayMs: 50,
            ct
        );
        var drainEnded = Stopwatch.GetTimestamp();
        await host.StopAsync(ct);

        var (completed, failed, firstComp, lastComp, curve) = await ScanDrainRowsAsync(reader, clock, ct);
        var footprint = await StorageFootprintCollector.CaptureAsync(state, ct);
        var wholeRate = completed / Math.Max(1e-9, Seconds(drainEnded - drainStart));
        var steadyRate = DrainCurve.SteadyRate(curve, completed, Stopwatch.Frequency) ?? wholeRate;
        var dbDrainSeconds = lastComp > firstComp ? Seconds(lastComp - firstComp) : Seconds(drainEnded - drainStart);

        var metrics = BaseMetrics(executors, jobCount, completed, workerStartupMs);
        metrics["primary_rate"] = new(steadyRate, "jobs/second", Reason: "20th to 80th percentile completion rate on the database clock.");
        metrics["db_steady_drain_rate"] = new(steadyRate, "jobs/second");
        metrics["whole_cohort_rate"] = new(wholeRate, "jobs/second");
        metrics["db_drain_seconds"] = new(dbDrainSeconds, "seconds");
        if (workMs > 0)
        {
            var theoreticalMax = executors * (1000.0 / workMs);
            metrics["slot_utilization_pct"] = new(steadyRate / theoreticalMax * 100.0, "percent");
        }
        List<string> evidence = [];
        AttachFootprint(run.Bundle, tag, footprint, completed, metrics, evidence);

        var passed = drained && completed == jobCount && failed == 0;
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"  PARITY {run.Provider} {phase}: steady={steadyRate:N0} jobs/s | whole={wholeRate:N0} jobs/s | db_span={dbDrainSeconds:F2}s{(workMs > 0 ? $" | util={metrics["slot_utilization_pct"].Value:F1}%" : "")}{(footprint is not null ? $" | db={footprint.LiveBytes / 1048576.0:F1}MB" : "")}"
            )
        );
        return BuildResult(run, phase, passed, drained, failed, jobCount - completed, metrics, evidence);
    }

    private static async Task<CaseResult> RunUnpacedAsync(ScenarioRun run, int jobCount, int calls, int executors)
    {
        var ct = run.Ct;
        var tag = $"{run.Provider}-{run.Scenario.Id}-unpaced";
        Console.WriteLine($"  START {tag} ({jobCount:N0} jobs, calls={calls}, executors={executors})");
        var state = run.Environment.Trial(run.Bundle.Resolve($"repro/state/{tag}"));
        using var pin = OwnedWorker.PinCurrentProcess();
        var recorder = new ParityRecorder();
        recorder.Prepare(jobCount);

        using var host = await RuntimeHost.StartAsync(
            state.Provider,
            state.EnqueueConnectionString(calls + InProcessWorkerConnections),
            state.Schema,
            worker: true,
            migrate: true,
            ct,
            executors: executors,
            workerNamespace: "verify",
            parity: recorder
        );
        var jobs = host.Services.GetRequiredService<IJobs>();
        var reader = new DurableReader(state);
        var systemJobIds = await reader.SystemJobIdsAsync(ct);
        await state.CheckpointAsync(ct);
        var clock = await reader.ClockAsync(ct);

        var enqueuedTicks = new long[jobCount];
        var jobIds = new long[jobCount];
        var nextOrdinal = -1;
        var started = Stopwatch.GetTimestamp();

        var producers = Enumerable
            .Range(0, calls)
            .Select(_ =>
                Task.Run(
                    async () =>
                    {
                        while (true)
                        {
                            var ordinal = Interlocked.Increment(ref nextOrdinal);
                            if (ordinal >= jobCount)
                            {
                                return;
                            }
                            Volatile.Write(ref enqueuedTicks[ordinal], Stopwatch.GetTimestamp());
                            var res = await jobs.EnqueueAsync(
                                new EnqueueJobRequest(
                                    "verify",
                                    "parity-work",
                                    JobPayload.Json(new ParityInput(ordinal, 0), WorkJson.Default.ParityInput)
                                ),
                                ct
                            );
                            Volatile.Write(ref jobIds[ordinal], res.JobId);
                        }
                    },
                    ct
                )
            )
            .ToArray();
        await Task.WhenAll(producers);
        var enqueueEnded = Stopwatch.GetTimestamp();

        var drained = await run.Plan.TryDrainAsync(
            () => reader.RemainingCountAsync(systemJobIds, ct),
            left => run.Plan.Deadline(left, 0, state.DrainRate),
            enqueueEnded,
            delayMs: 25,
            ct
        );
        var drainEnded = Stopwatch.GetTimestamp();
        await host.StopAsync(ct);

        var (completed, failed, lastComp, _, startHist, returnHist, writeHist) = await CollectLatenciesAsync(
            reader,
            clock,
            recorder,
            jobIds,
            enqueuedTicks,
            scheduledTicks: enqueuedTicks,
            measuredFromOrdinal: 0,
            windowStartTick: 0,
            windowEndTick: long.MaxValue,
            ct
        );
        var footprint = await StorageFootprintCollector.CaptureAsync(state, ct);
        var endTick = lastComp > started ? lastComp : drainEnded;
        var throughputRate = completed / Math.Max(1e-9, Seconds(endTick - started));
        var enqueueRate = completed / Math.Max(1e-9, Seconds(enqueueEnded - started));

        var metrics = BaseMetrics(executors, jobCount, completed, 0);
        metrics["primary_rate"] = new(
            throughputRate,
            "jobs/second",
            Reason: "Unpaced enqueue-plus-execute throughput until final durable completion."
        );
        metrics["unpaced_throughput_rate"] = new(throughputRate, "jobs/second");
        metrics["enqueue_rate"] = new(enqueueRate, "jobs/second");
        metrics["enqueue_calls"] = new(calls, "calls");
        AddLatencyMetrics(metrics, "start", startHist);
        AddLatencyMetrics(metrics, "handler_return", returnHist);
        AddLatencyMetrics(metrics, "completion_write", writeHist);

        List<string> evidence = [];
        AttachFootprint(run.Bundle, tag, footprint, completed, metrics, evidence);
        var passed = drained && completed == jobCount && failed == 0;
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"  PARITY {run.Provider} unpaced: {throughputRate:N0} jobs/s (enq {enqueueRate:N0}/s) | start p50/p99={Fmt(startHist)} | return p50/p99={Fmt(returnHist)} | completion write p50/p99={Fmt(writeHist)}"
            )
        );
        return BuildResult(run, "unpaced", passed, drained, failed, jobCount - completed, metrics, evidence);
    }

    private static async Task<CaseResult> RunPacedAsync(ScenarioRun run, int rate, int warmupSeconds, int windowSeconds, int executors)
    {
        var ct = run.Ct;
        var phase = string.Create(CultureInfo.InvariantCulture, $"latency-{rate}");
        var tag = $"{run.Provider}-{run.Scenario.Id}-{phase}";
        var maxArrivals = Math.Max(1, rate * (warmupSeconds + windowSeconds));
        var warmupCount = rate * warmupSeconds;
        var calls = Math.Clamp(rate / 8, 8, 256);
        Console.WriteLine($"  START {tag} (rate={rate}/s, warmup={warmupSeconds}s, window={windowSeconds}s, executors={executors})");

        var state = run.Environment.Trial(run.Bundle.Resolve($"repro/state/{tag}"));
        using var pin = OwnedWorker.PinCurrentProcess();
        var recorder = new ParityRecorder();
        recorder.Prepare(maxArrivals);

        using var host = await RuntimeHost.StartAsync(
            state.Provider,
            state.EnqueueConnectionString(calls + InProcessWorkerConnections),
            state.Schema,
            worker: true,
            migrate: true,
            ct,
            executors: executors,
            workerNamespace: "verify",
            parity: recorder
        );
        var jobs = host.Services.GetRequiredService<IJobs>();
        var reader = new DurableReader(state);
        var systemJobIds = await reader.SystemJobIdsAsync(ct);
        await state.CheckpointAsync(ct);
        var clock = await reader.ClockAsync(ct);

        var scheduledTicks = new long[maxArrivals];
        var enqueuedTicks = new long[maxArrivals];
        var jobIds = new long[maxArrivals];
        var streamStart = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 10;
        var windowStart = streamStart + warmupSeconds * Stopwatch.Frequency;
        var windowEnd = windowStart + windowSeconds * Stopwatch.Frequency;
        var ticksPerJob = Stopwatch.Frequency / (double)rate;
        var channel = Channel.CreateBounded<int>(
            new BoundedChannelOptions(calls * 2) { SingleWriter = true, FullMode = BoundedChannelFullMode.Wait }
        );
        var submitted = 0;

        var dispatcher = Task.Run(
            async () =>
            {
                try
                {
                    var spinner = new SpinWait();
                    for (var i = 0; i < maxArrivals; i++)
                    {
                        var target = streamStart + (long)(i * ticksPerJob);
                        var now = Stopwatch.GetTimestamp();
                        // Time-bound the trial when a slower provider saturates below the offered rate.
                        if (now >= windowEnd)
                        {
                            break;
                        }
                        while (now < target)
                        {
                            var remainingMs = (target - now) * 1000.0 / Stopwatch.Frequency;
                            if (remainingMs > 16)
                            {
                                await Task.Delay((int)(remainingMs - 10), ct);
                            }
                            else if (remainingMs > 2)
                            {
                                Thread.Sleep(1);
                            }
                            else
                            {
                                spinner.SpinOnce();
                            }
                            now = Stopwatch.GetTimestamp();
                        }
                        if (now >= windowEnd)
                        {
                            break;
                        }
                        Volatile.Write(ref scheduledTicks[i], target);
                        await channel.Writer.WriteAsync(i, ct);
                        Volatile.Write(ref submitted, i + 1);
                    }
                }
                finally
                {
                    channel.Writer.TryComplete();
                }
            },
            ct
        );

        var producers = Enumerable
            .Range(0, calls)
            .Select(_ =>
                Task.Run(
                    async () =>
                    {
                        await foreach (var ordinal in channel.Reader.ReadAllAsync(ct))
                        {
                            Volatile.Write(ref enqueuedTicks[ordinal], Stopwatch.GetTimestamp());
                            var res = await jobs.EnqueueAsync(
                                new EnqueueJobRequest(
                                    "verify",
                                    "parity-work",
                                    JobPayload.Json(new ParityInput(ordinal, 0), WorkJson.Default.ParityInput)
                                ),
                                ct
                            );
                            Volatile.Write(ref jobIds[ordinal], res.JobId);
                        }
                    },
                    ct
                )
            )
            .ToArray();

        await dispatcher;
        await Task.WhenAll(producers);
        var totalSubmitted = Volatile.Read(ref submitted);
        var drainStart = Stopwatch.GetTimestamp();
        var drained = await run.Plan.TryDrainAsync(
            () => reader.RemainingCountAsync(systemJobIds, ct),
            left => run.Plan.Deadline(left, 0, state.DrainRate),
            drainStart,
            delayMs: 25,
            ct
        );
        await host.StopAsync(ct);

        var measuredFrom = Math.Min(warmupCount, totalSubmitted / 2);
        var (completed, failed, _, windowCompleted, startHist, returnHist, writeHist) = await CollectLatenciesAsync(
            reader,
            clock,
            recorder,
            jobIds.AsSpan(0, totalSubmitted).ToArray(),
            enqueuedTicks,
            scheduledTicks,
            measuredFrom,
            windowStart,
            windowEnd,
            ct
        );
        var footprint = await StorageFootprintCollector.CaptureAsync(state, ct);
        var achievedRate = windowCompleted / Math.Max(1e-9, (double)windowSeconds);

        var metrics = BaseMetrics(executors, totalSubmitted, completed, 0);
        metrics["offered_rate"] = new(rate, "jobs/second");
        metrics["primary_rate"] = new(achievedRate, "jobs/second");
        metrics["window_completed_rate"] = new(achievedRate, "jobs/second");
        metrics["enqueue_calls"] = new(calls, "calls");
        AddLatencyMetrics(metrics, "start", startHist);
        AddLatencyMetrics(metrics, "handler_return", returnHist);
        AddLatencyMetrics(metrics, "completion_write", writeHist);

        List<string> evidence = [];
        AttachFootprint(run.Bundle, tag, footprint, completed, metrics, evidence);
        var passed = drained && completed == totalSubmitted && failed == 0;
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"  PARITY {run.Provider} {phase}: achieved={achievedRate:N0}/{rate:N0} jobs/s | start p50/p99={Fmt(startHist)} | return p50/p99={Fmt(returnHist)} | completion write p50/p99={Fmt(writeHist)}"
            )
        );
        return BuildResult(run, phase, passed, drained, failed, totalSubmitted - completed, metrics, evidence);
    }

    private static async Task<(long Completed, long Failed, long FirstComp, long LastComp, DrainSample[] Curve)> ScanDrainRowsAsync(
        DurableReader reader,
        DatabaseClock clock,
        CancellationToken ct
    )
    {
        long completed = 0;
        long failed = 0;
        var first = long.MaxValue;
        var last = long.MinValue;
        Dictionary<long, long> buckets = [];
        await foreach (var page in reader.RootPagesAsync(ct))
        {
            foreach (var row in page)
            {
                if (row.Status == 100 && row.Result == "ok")
                {
                    completed++;
                    var at = clock.ToStopwatch(row.Modified);
                    first = Math.Min(first, at);
                    last = Math.Max(last, at);
                    var bucket = at / BucketTicks;
                    buckets[bucket] = buckets.GetValueOrDefault(bucket) + 1;
                }
                else
                {
                    failed++;
                }
            }
        }
        long cumulative = 0;
        var curve = buckets
            .OrderBy(kv => kv.Key)
            .Select(kv => new DrainSample((kv.Key + 1) * BucketTicks, cumulative += kv.Value))
            .ToArray();
        return (completed, failed, first == long.MaxValue ? 0 : first, last == long.MinValue ? 0 : last, curve);
    }

    private static async Task<(
        long Completed,
        long Failed,
        long LastComp,
        long WindowCompleted,
        LatencyHistogram Start,
        LatencyHistogram HandlerReturn,
        LatencyHistogram CompletionWrite
    )> CollectLatenciesAsync(
        DurableReader reader,
        DatabaseClock clock,
        ParityRecorder recorder,
        long[] jobIds,
        long[] enqueuedTicks,
        long[] scheduledTicks,
        int measuredFromOrdinal,
        long windowStartTick,
        long windowEndTick,
        CancellationToken ct
    )
    {
        var idToOrdinal = new Dictionary<long, int>(jobIds.Length);
        for (var i = 0; i < jobIds.Length; i++)
        {
            if (jobIds[i] > 0)
            {
                idToOrdinal[jobIds[i]] = i;
            }
        }
        var startHist = new LatencyHistogram();
        var returnHist = new LatencyHistogram();
        var writeHist = new LatencyHistogram();
        long completed = 0;
        long failed = 0;
        long lastComp = 0;
        long windowCompleted = 0;
        await foreach (var page in reader.RootPagesAsync(ct))
        {
            foreach (var row in page)
            {
                if (row.Status != 100 || row.Result != "ok")
                {
                    failed++;
                    continue;
                }
                completed++;
                var completedTick = clock.ToStopwatch(row.Modified);
                lastComp = Math.Max(lastComp, completedTick);
                if (completedTick >= windowStartTick && completedTick <= windowEndTick)
                {
                    windowCompleted++;
                }
                if (!idToOrdinal.TryGetValue(row.JobId, out var ordinal) || ordinal < measuredFromOrdinal)
                {
                    continue;
                }
                // Measure paced latency from the scheduled arrival instant (not producer pickup after channel backpressure)
                // to avoid coordinated omission; unpaced phases pass enqueuedTicks for both arrays.
                var origin = Volatile.Read(ref scheduledTicks[ordinal]);
                if (origin <= 0)
                {
                    origin = Volatile.Read(ref enqueuedTicks[ordinal]);
                }
                var startedTick = recorder.Started(ordinal);
                var returnedTick = recorder.Returned(ordinal);
                if (startedTick >= origin)
                {
                    startHist.Record(Ms(startedTick - origin));
                }
                if (returnedTick >= origin)
                {
                    returnHist.Record(Ms(returnedTick - origin));
                }
                writeHist.Record(Ms(Math.Max(0, completedTick - origin)));
            }
        }
        return (completed, failed, lastComp, windowCompleted, startHist, returnHist, writeHist);
    }

    private static Dictionary<string, Metric> BaseMetrics(int executors, int intended, long completed, double workerStartupMs) =>
        new(StringComparer.Ordinal)
        {
            ["worker_processes"] = new(1, "processes"),
            ["namespace_count"] = new(1, "namespaces"),
            ["executors_per_worker"] = new(executors, "executors"),
            ["batch_size"] = new(1, "roots/call"),
            ["intended_roots"] = new(intended, "roots"),
            ["acknowledged_roots"] = new(completed, "roots"),
            ["worker_startup"] = new(workerStartupMs, "milliseconds"),
        };

    private static void AddLatencyMetrics(Dictionary<string, Metric> metrics, string prefix, LatencyHistogram histogram)
    {
        foreach (var (suffix, q) in new[] { ("p50", 0.50), ("p95", 0.95), ("p99", 0.99) })
        {
            metrics[$"{prefix}_latency_{suffix}"] = histogram.Percentile(q) is { } value
                ? new(value, "milliseconds")
                : Metric.Missing("milliseconds", $"No {prefix} latency samples.");
        }
    }

    private static void AttachFootprint(
        EvidenceBundle bundle,
        string tag,
        StorageFootprint? footprint,
        long completed,
        Dictionary<string, Metric> metrics,
        List<string> evidence
    )
    {
        if (footprint is null)
        {
            return;
        }
        foreach (var (key, value) in footprint.ToMetrics(completed))
        {
            metrics[key] = value;
        }
        var path = $"histories/{tag}-storage-footprint.json";
        bundle.Write(path, footprint, TrialJson.Default.StorageFootprint);
        evidence.Add(path);
    }

    private static CaseResult BuildResult(
        ScenarioRun run,
        string phase,
        bool passed,
        bool drained,
        long failed,
        long unresolved,
        Dictionary<string, Metric> metrics,
        List<string> evidence
    ) =>
        new(
            run.Scenario.Id,
            run.Provider,
            phase,
            1,
            passed ? "PASS" : "FAIL",
            passed ? null : $"Parity sub-benchmark {phase} failed (drained={drained}, failed={failed}, unresolved={unresolved}).",
            failed == 0 ? "PASS" : "FAIL",
            drained && unresolved == 0 ? "PASS" : "FAIL",
            passed ? "COMPLETE" : "INCOMPLETE",
            passed ? "VALID" : "UNSTABLE",
            metrics,
            evidence,
            "Single-engine Acta 40-slot throughput and latency profile (drain/completion check only; informational metrics)"
        );

    private static string Fmt(LatencyHistogram histogram) =>
        histogram.Percentile(0.50) is { } p50 && histogram.Percentile(0.99) is { } p99
            ? string.Create(CultureInfo.InvariantCulture, $"{p50:F1}/{p99:F1}ms")
            : "n/a";

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    private static double Seconds(long ticks) => ticks / (double)Stopwatch.Frequency;
}
