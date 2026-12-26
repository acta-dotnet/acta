using System.Diagnostics;
using System.Diagnostics.Metrics;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Acta.Tests.Runtime;

/// <summary>
/// How many rows the claimer asks for, where its next claim starts, and what it does when the claim query itself fails - a database outage, a
/// failover, a connection pool exhausted. A failed claim must not tear the loop down and must not
/// retry at the anti-spin poll floor either - the floor exists for deadline races, and hammering a down database at
/// that cadence spams errors many times a second - so it backs off a full safety interval and says how long it is
/// waiting. A stop landing during that backoff, or on the claim call itself, must end the loop cleanly rather than
/// fault it, because the loop's task is awaited by the host's shutdown, and every permit the claim took comes back.
/// </summary>
public sealed class WorkerClaimerTests
{
    private const string Namespace = "orders";

    [Fact]
    public async Task A_claim_asks_for_every_free_executor()
    {
        // A claim starts what it claims, so it asks for a row per free executor, and at its start a worker has every
        // one free. An empty claim gives them all back.
        using var cts = new CancellationTokenSource();
        var store = new ClaimStore(_ =>
        {
            cts.Cancel();
            return [];
        });
        var (claimer, registry) = Claimer(store, new RecordingLogger(), TimeSpan.FromMinutes(10), executors: 100);

        await claimer.RunAsync(cts.Token, cts.Token).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.Equal([100], store.Limits);
        Assert.Equal(100, registry.Permits.CurrentCount);
    }

    [Fact(DisplayName = "A claim takes at most the rows its provider claims at once, and the next claim takes the rest")]
    public async Task A_claim_takes_at_most_the_providers_rows()
    {
        using var cts = new CancellationTokenSource();
        ClaimStore? store = null;
        store = new ClaimStore(_ =>
        {
            if (store!.Calls == 2)
            {
                cts.Cancel();
                return [];
            }
            return [.. Enumerable.Range(1, store.Limits[^1]).Select(id => ClaimRow(id))];
        });
        var (claimer, registry) = Claimer(store, new RecordingLogger(), TimeSpan.FromMinutes(10), executors: 100, maxClaim: 64);

        await claimer.RunAsync(cts.Token, cts.Token).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        // The first claim came back full and its rows hold their executors, so the second asks for the ones left.
        Assert.Equal([64, 36], store.Limits);
        while (registry.Claimed.Reader.TryRead(out var claimed))
        {
            registry.Remove(claimed);
        }
        Assert.Equal(100, registry.Permits.CurrentCount);
    }

    [Fact]
    public async Task An_idle_claim_loop_sleeps_at_most_the_safety_poll_and_draws_each_sleep_anew()
    {
        using var cts = new CancellationTokenSource();
        var safetyPoll = TimeSpan.FromMinutes(1);
        var sleeps = new List<TimeSpan>();
        var wakeup = new IdleWakeup(sleep =>
        {
            sleeps.Add(sleep);
            if (sleeps.Count == 100)
            {
                cts.Cancel();
            }
        });
        var (claimer, _) = Claimer(Idle(), new RecordingLogger(), safetyPoll, wakeup: wakeup);

        await claimer.RunAsync(cts.Token, cts.Token).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.All(sleeps, sleep => Assert.InRange(sleep, safetyPoll * 0.8, safetyPoll));
        Assert.True(sleeps.Distinct().Count() > 1, "Every idle sleep was the same.");
    }

    [Fact(
        DisplayName = "An empty claim from a watermark whose horizon is due is followed by a claim from the head, with no idle sleep between"
    )]
    public async Task An_empty_claim_from_a_watermark_with_a_due_horizon_claims_from_the_head_at_once()
    {
        var (bands, sleptAfterCall) = await EmptyClaimFromAWatermarkAsync(HorizonNow.AddSeconds(-1), TestContext.Current.CancellationToken);

        byte?[] expected = [null, (byte)JobPriority.High, null];
        Assert.Equal(expected, bands);
        Assert.DoesNotContain(sleptAfterCall, n => n < 3);
    }

    [Fact(
        DisplayName = "An empty claim from a watermark whose horizon is not yet due sleeps before the next claim, as one from the head does"
    )]
    public async Task An_empty_claim_from_a_watermark_with_a_later_horizon_sleeps()
    {
        var (bands, sleptAfterCall) = await EmptyClaimFromAWatermarkAsync(HorizonNow.AddMinutes(1), TestContext.Current.CancellationToken);

        byte?[] expected = [null, (byte)JobPriority.High, null];
        Assert.Equal(expected, bands);
        Assert.Equal(2, sleptAfterCall[0]);
    }

    private static readonly DateTime HorizonNow = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// One claim of a High row fills the worker's one executor; the claim after it, from that row's watermark, finds
    /// nothing and answers a horizon at <paramref name="nextReadyAtUtc"/>; the third claim ends the run. Returns each
    /// claim's band and the claim count at each idle sleep, from the first trial whose second claim started from the
    /// watermark: one that starts after the head-claim interval seeks from the head and shows nothing.
    /// </summary>
    private static async Task<(IReadOnlyList<byte?> Bands, List<int> SleptAfterCall)> EmptyClaimFromAWatermarkAsync(
        DateTime nextReadyAtUtc,
        CancellationToken ct
    )
    {
        var guard = Stopwatch.StartNew();
        while (true)
        {
            var trial = await EmptyClaimFromAWatermarkTrialAsync(nextReadyAtUtc, ct);
            if (trial.Bands[1] is not null || guard.Elapsed >= TimeSpan.FromSeconds(30))
            {
                return trial;
            }
        }
    }

    private static async Task<(IReadOnlyList<byte?> Bands, List<int> SleptAfterCall)> EmptyClaimFromAWatermarkTrialAsync(
        DateTime nextReadyAtUtc,
        CancellationToken ct,
        ActaMetrics? metrics = null
    )
    {
        using var cts = new CancellationTokenSource();
        var calls = 0;
        var store = new ClaimStore(_ =>
        {
            var n = Interlocked.Increment(ref calls);
            if (n == 1)
            {
                return [ClaimRow(1, JobPriority.High)];
            }
            if (n == 2)
            {
                return [HorizonRow(nextReadyAtUtc)];
            }
            cts.Cancel();
            return [];
        });
        var sleptAfterCall = new List<int>();
        var wakeup = new IdleWakeup(_ =>
        {
            lock (sleptAfterCall)
            {
                sleptAfterCall.Add(Volatile.Read(ref calls));
            }
        });
        var (claimer, registry) = Claimer(
            store,
            new RecordingLogger(),
            TimeSpan.FromMinutes(10),
            executors: 1,
            wakeup: wakeup,
            metrics: metrics
        );

        var run = claimer.RunAsync(cts.Token, cts.Token);
        registry.Remove(await registry.Claimed.Reader.ReadAsync(ct));
        await run.WaitAsync(TimeSpan.FromSeconds(30), ct);
        return (store.Bands, sleptAfterCall);
    }

    [Fact]
    public async Task Each_claim_the_database_answered_records_its_duration_tagged_by_where_it_sought_from()
    {
        var ct = TestContext.Current.CancellationToken;
        using var metrics = new ActaMetrics();
        var sought = new List<object?>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (ReferenceEquals(instrument.Meter, metrics.Meter) && instrument.Name == "acta.claims.duration")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        // The claim loop is the one writer, and it has ended before a trial returns.
        listener.SetMeasurementEventCallback<double>((_, _, tags, _) => sought.Add(tags.ToArray().Single(tag => tag.Key == "from").Value));
        listener.Start();

        // A second claim that starts after the head-claim interval seeks from the head, so a trial is repeated until one
        // sought from the watermark.
        var guard = Stopwatch.StartNew();
        IReadOnlyList<byte?> bands;
        do
        {
            sought.Clear();
            (bands, _) = await EmptyClaimFromAWatermarkTrialAsync(HorizonNow.AddMinutes(1), ct, metrics);
        } while (bands[1] is null && guard.Elapsed < TimeSpan.FromSeconds(30));

        Assert.Equal(["head", "watermark", "head"], sought);
    }

    [Fact]
    public async Task A_claim_waits_for_a_free_executor()
    {
        var ct = TestContext.Current.CancellationToken;
        using var cts = new CancellationTokenSource();
        var secondClaim = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var store = new ClaimStore(_ =>
        {
            var n = Interlocked.Increment(ref calls);
            if (n == 1)
            {
                return [ClaimRow(1), ClaimRow(2)];
            }
            secondClaim.TrySetResult();
            cts.Cancel();
            return [ClaimRow(3)];
        });

        var (claimer, registry) = Claimer(store, new RecordingLogger(), TimeSpan.FromMinutes(10), executors: 2);

        var run = claimer.RunAsync(cts.Token, cts.Token);
        var job1 = await registry.Claimed.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        var job2 = await registry.Claimed.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);

        await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
        Assert.Equal(1, store.Calls);
        Assert.Equal(0, registry.Permits.CurrentCount);

        // One executor comes free, and the next claim asks for one row.
        registry.Remove(job1);
        await secondClaim.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        await run.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal([2, 1], store.Limits);
        registry.Remove(job2);
        while (registry.Claimed.Reader.TryRead(out var remaining))
        {
            registry.Remove(remaining);
        }
    }

    [Fact]
    public async Task An_executor_whose_last_write_is_under_way_takes_the_next_claim()
    {
        var ct = TestContext.Current.CancellationToken;
        using var cts = new CancellationTokenSource();
        // Hands out no more rows than a claim asks for, as the database does: the loop may claim between the two
        // permits coming back, and then asks for one.
        var queued = new Queue<long>([1, 2, 3, 4]);
        ClaimStore? store = null;
        store = new ClaimStore(_ =>
        {
            var rows = new List<ClaimJobsRow>();
            var limit = store!.Limits[^1];
            while (rows.Count < limit && queued.TryDequeue(out var jobId))
            {
                rows.Add(ClaimRow(jobId));
            }
            return rows;
        });
        var (claimer, registry) = Claimer(store, new RecordingLogger(), TimeSpan.FromMinutes(10));

        var run = claimer.RunAsync(cts.Token, cts.Token);
        // Both handlers have ended: the entries stay registered until their completions land, and the permits are back.
        registry.ReleasePermit(await registry.Claimed.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct));
        registry.ReleasePermit(await registry.Claimed.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct));

        await registry.Claimed.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        await registry.Claimed.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(4, registry.Count());

        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10), ct);
    }

    [Fact(DisplayName = "Executors that come free one after another make one claim")]
    public void Executors_that_come_free_one_after_another_make_one_claim()
    {
        using var cts = new CancellationTokenSource();
        var calls = 0;
        var store = new ClaimStore(_ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                return [ClaimRow(1), ClaimRow(2), ClaimRow(3), ClaimRow(4)];
            }
            cts.Cancel();
            return [];
        });
        var (claimer, registry) = Claimer(store, new RecordingLogger(), TimeSpan.FromMinutes(10), executors: 4);

        // The loop runs on a context this test steps, so the permits come back exactly while the loop yields for them.
        var steps = new SteppedContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(steps);
        try
        {
            var run = claimer.RunAsync(cts.Token, cts.Token);
            steps.StepUntil(() => registry.Claimed.Reader.Count == 4);
            var jobs = new List<InFlightJob>();
            while (registry.Claimed.Reader.TryRead(out var job))
            {
                jobs.Add(job);
            }

            // An executor comes free and the loop takes its permit; each time it looks again, one more has come free.
            registry.Remove(jobs[0]);
            steps.Step();
            registry.Remove(jobs[1]);
            steps.Step();
            Assert.Equal(1, store.Calls);
            registry.Remove(jobs[2]);
            steps.StepUntil(() => run.IsCompleted);

            Assert.Equal([4, 3], store.Limits);
            registry.Remove(jobs[3]);
            Assert.Equal(4, registry.Permits.CurrentCount);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact(DisplayName = "A drain that comes while executors gather claims nothing more")]
    public void A_drain_that_comes_while_executors_gather_claims_nothing_more()
    {
        using var cts = new CancellationTokenSource();
        var store = new ClaimStore(_ => [ClaimRow(1), ClaimRow(2)]);
        var (claimer, registry) = Claimer(store, new RecordingLogger(), TimeSpan.FromMinutes(10), executors: 2);

        var steps = new SteppedContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(steps);
        try
        {
            // The host stays up and only the drain is asked for, as a clean stop does.
            var run = claimer.RunAsync(CancellationToken.None, cts.Token);
            steps.StepUntil(() => registry.Claimed.Reader.Count == 2);
            Assert.True(registry.Claimed.Reader.TryRead(out var first));
            Assert.True(registry.Claimed.Reader.TryRead(out var second));

            // An executor comes free, the loop takes its permit and yields for more, and the drain lands in that yield.
            registry.Remove(first);
            steps.Step();
            cts.Cancel();
            steps.StepUntil(() => run.IsCompleted);

            Assert.Equal(1, store.Calls);
            registry.Remove(second);
            Assert.Equal(2, registry.Permits.CurrentCount);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    /// <summary>A synchronization context that runs what is posted to it only when the test says so, one continuation a step.</summary>
    private sealed class SteppedContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _posted = new();

        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (_posted)
            {
                _posted.Enqueue((d, state));
                Monitor.Pulse(_posted);
            }
        }

        /// <summary>Runs the next posted continuation, waiting for one to arrive.</summary>
        public void Step()
        {
            (SendOrPostCallback Callback, object? State) next;
            lock (_posted)
            {
                while (_posted.Count == 0)
                {
                    Assert.True(Monitor.Wait(_posted, TimeSpan.FromSeconds(30)), "The loop posted nothing to run.");
                }
                next = _posted.Dequeue();
            }
            next.Callback(next.State);
        }

        public void StepUntil(Func<bool> done)
        {
            for (var steps = 0; !done(); steps++)
            {
                Assert.True(steps < 100, "The loop kept posting continuations.");
                Step();
            }
        }
    }

    private static ClaimJobsRow ClaimRow(long jobId, JobPriority priority = JobPriority.Normal) =>
        new(
            JobId: jobId,
            JobRef: JobRef.New(),
            JobKindCode: JobKind.Ordinary,
            DefinitionId: 1,
            ParentJobId: null,
            TenantId: null,
            CorrelationKey: null,
            ConcurrencyKey: null,
            InputFormatId: 0,
            Input: null,
            EventRecordingCode: EventRecording.Audit,
            LaneId: null,
            JobPriorityCode: priority,
            NextRunAtUtc: DateTime.UtcNow,
            ExecutionNumber: 1,
            FailureCount: 0,
            CreatedAtUtc: DateTime.UtcNow,
            DbNowUtc: DateTime.UtcNow,
            NextReadyAtUtc: null
        );

    /// <summary>The sentinel row an empty claim answers: no job, the database clock at <see cref="HorizonNow"/>.</summary>
    private static ClaimJobsRow HorizonRow(DateTime nextReadyAtUtc) =>
        new(
            JobId: null,
            JobRef: null,
            JobKindCode: null,
            DefinitionId: null,
            ParentJobId: null,
            TenantId: null,
            CorrelationKey: null,
            ConcurrencyKey: null,
            InputFormatId: null,
            Input: null,
            EventRecordingCode: null,
            LaneId: null,
            JobPriorityCode: null,
            NextRunAtUtc: null,
            ExecutionNumber: null,
            FailureCount: null,
            CreatedAtUtc: null,
            DbNowUtc: HorizonNow,
            NextReadyAtUtc: nextReadyAtUtc
        );

    [Fact]
    public async Task A_failing_claim_backs_off_and_keeps_claiming()
    {
        var log = new RecordingLogger();
        var store = new ClaimStore(_ => throw new InvalidOperationException("synthetic database outage"));
        var (claimer, registry) = Claimer(store, log, TimeSpan.FromMilliseconds(20));

        using var cts = new CancellationTokenSource();
        var running = claimer.RunAsync(cts.Token, cts.Token);

        // Two failures is the fact: the loop retried after the first rather than exiting. A hang guard,
        // not a measurement - only a loop that stopped fails to reach this.
        await WaitUntil(() => ClaimErrors(log).Count >= 2, TimeSpan.FromSeconds(30));

        cts.Cancel();
        await running; // Completes rather than faults: the outage never escapes to the host's WhenAll.

        Assert.All(ClaimErrors(log), e => Assert.Contains("backing off 20ms before retry", e.Message, StringComparison.Ordinal));
        Assert.True(store.Calls >= 2);
        Assert.Equal(Executors, registry.Permits.CurrentCount);
    }

    [Fact]
    public async Task A_stop_during_the_backoff_ends_the_loop_instead_of_waiting_it_out()
    {
        // The backoff is a full safety interval - a minute in some deployments - so a stop landing inside
        // it has to break out. The safety interval here is 10 minutes: only the break makes this return.
        var log = new RecordingLogger();
        using var cts = new CancellationTokenSource();
        var store = new ClaimStore(_ =>
        {
            cts.Cancel();
            throw new InvalidOperationException("synthetic connection torn down at shutdown");
        });
        var (claimer, _) = Claimer(store, log, TimeSpan.FromMinutes(10));

        await claimer.RunAsync(cts.Token, cts.Token).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.Single(ClaimErrors(log));
        Assert.Equal(1, store.Calls);
    }

    [Fact]
    public async Task A_stop_landing_on_the_claim_call_ends_the_loop_without_calling_it_a_failure()
    {
        // The claim was cancelled by the stop, not broken by the database. Logging that as an error would put
        // a red line in every clean shutdown, and the permits still have to come back.
        var log = new RecordingLogger();
        using var cts = new CancellationTokenSource();
        var store = new ClaimStore(ct =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });
        var (claimer, registry) = Claimer(store, log, TimeSpan.FromMinutes(10));

        await claimer.RunAsync(cts.Token, cts.Token).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.DoesNotContain(log.Entries, e => e.Level == LogLevel.Error);
        Assert.Equal(1, store.Calls);
        Assert.Equal(Executors, registry.Permits.CurrentCount);
    }

    private static ClaimStore Idle() => new(_ => []);

    [Fact]
    public void A_full_claim_starts_the_next_one_a_margin_behind_its_latest_due_instant()
    {
        var latest = new DateTime(2026, 10, 16, 12, 0, 1, DateTimeKind.Utc);
        ClaimedJob[] claimed = [Claimed(latest.AddMilliseconds(-500)), Claimed(latest), Claimed(latest.AddMilliseconds(-200))];

        Assert.Equal((latest.AddMilliseconds(-10), JobPriority.Normal), WorkerClaimer.NextClaimFrom(claimed, asked: 3));
    }

    [Fact(DisplayName = "A full claim across bands starts the next one in its lowest band, at that band's latest due instant")]
    public void A_full_claim_across_bands_starts_the_next_one_in_its_lowest_band()
    {
        var latest = new DateTime(2026, 10, 16, 12, 0, 1, DateTimeKind.Utc);
        ClaimedJob[] claimed =
        [
            Claimed(latest, JobPriority.High),
            Claimed(latest.AddMilliseconds(-50)),
            Claimed(latest.AddMilliseconds(-30)),
        ];

        Assert.Equal((latest.AddMilliseconds(-40), JobPriority.Normal), WorkerClaimer.NextClaimFrom(claimed, asked: 3));
    }

    [Fact]
    public void A_short_or_empty_claim_starts_the_next_one_at_the_head()
    {
        Assert.Null(WorkerClaimer.NextClaimFrom([Claimed(DateTime.UtcNow)], asked: 2));
        Assert.Null(WorkerClaimer.NextClaimFrom([], asked: 1));
    }

    [Fact]
    public void A_full_claim_due_within_the_margin_of_the_earliest_instant_starts_the_next_one_at_the_head()
    {
        Assert.Null(WorkerClaimer.NextClaimFrom([Claimed(DateTime.MinValue)], asked: 1));
    }

    [Theory(DisplayName = "While claims come back full, a claim starts at each band's head once the head-claim interval passes")]
    [InlineData(299, false)]
    [InlineData(300, true)]
    [InlineData(1000, true)]
    public void A_claim_behind_a_full_one_returns_to_the_head_each_interval(int sinceHeadClaimMs, bool fromHead)
    {
        var watermark = new DateTime(2026, 10, 16, 12, 0, 0, DateTimeKind.Utc);

        Assert.Equal(
            fromHead,
            WorkerClaimer.ClaimsFromHead(watermark, TimeSpan.FromMilliseconds(sinceHeadClaimMs), TimeSpan.FromMilliseconds(300))
        );
    }

    [Fact(DisplayName = "A claim with no watermark starts at each band's head however recently one did")]
    public void A_claim_with_no_watermark_starts_at_the_head()
    {
        Assert.True(WorkerClaimer.ClaimsFromHead(null, TimeSpan.Zero, TimeSpan.FromSeconds(1)));
    }

    [Theory(DisplayName = "A claim from the head that finds nothing behind the watermark doubles the interval, up to a second")]
    [InlineData(150, 300)]
    [InlineData(600, 1000)]
    [InlineData(1000, 1000)]
    public void A_head_claim_that_finds_nothing_behind_the_watermark_backs_off(int intervalMs, int nextMs)
    {
        var watermark = new DateTime(2026, 10, 16, 12, 0, 0, DateTimeKind.Utc);
        ClaimedJob[] claimed = [Claimed(watermark), Claimed(watermark.AddMilliseconds(5))];

        Assert.Equal(
            TimeSpan.FromMilliseconds(nextMs),
            WorkerClaimer.NextHeadClaimInterval(TimeSpan.FromMilliseconds(intervalMs), claimed, (watermark, JobPriority.Normal))
        );
    }

    [Fact(DisplayName = "A claim from the head that takes a row due before the watermark returns the interval to 150 ms")]
    public void A_head_claim_that_finds_a_row_behind_the_watermark_shortens_the_interval()
    {
        var watermark = new DateTime(2026, 10, 16, 12, 0, 0, DateTimeKind.Utc);
        ClaimedJob[] claimed = [Claimed(watermark.AddMilliseconds(5)), Claimed(watermark.AddMilliseconds(-1))];

        Assert.Equal(
            TimeSpan.FromMilliseconds(150),
            WorkerClaimer.NextHeadClaimInterval(TimeSpan.FromSeconds(1), claimed, (watermark, JobPriority.Normal))
        );
    }

    [Fact(DisplayName = "A claim from the head that takes a row in a band below the watermark's returns the interval to 150 ms")]
    public void A_head_claim_that_takes_a_row_below_the_watermark_band_shortens_the_interval()
    {
        var watermark = new DateTime(2026, 10, 16, 12, 0, 0, DateTimeKind.Utc);
        ClaimedJob[] claimed = [Claimed(watermark.AddMilliseconds(5), JobPriority.High), Claimed(watermark.AddMilliseconds(5))];

        Assert.Equal(
            TimeSpan.FromMilliseconds(150),
            WorkerClaimer.NextHeadClaimInterval(TimeSpan.FromSeconds(1), claimed, (watermark, JobPriority.High))
        );
    }

    private static ClaimedJob Claimed(DateTime due, JobPriority priority = JobPriority.Normal) =>
        new(
            JobId: 1,
            JobRef: JobRef.New(),
            Kind: JobKind.Ordinary,
            DefinitionId: 1,
            ParentJobId: null,
            TenantId: null,
            CorrelationKey: null,
            ConcurrencyKey: null,
            InputFormatId: 0,
            Input: ReadOnlyMemory<byte>.Empty,
            EventRecording: EventRecording.Audit,
            LaneId: null,
            Priority: priority,
            NextRunAtUtc: due,
            ExecutionNumber: 1,
            FailureCount: 0,
            CreatedAtUtc: due,
            WaitMs: null,
            ClaimedAtUtc: null
        );

    private static IReadOnlyList<RecordingLogger.Entry> ClaimErrors(RecordingLogger log) =>
        [.. log.Entries.Where(e => e.Level == LogLevel.Error && e.Message.Contains("claim iteration failed", StringComparison.Ordinal))];

    private const int Executors = 2;

    // No executor runs here: a claimed row stays in the hand-off channel until its test takes it.
    private static (WorkerClaimer Claimer, InFlightJobRegistry Registry) Claimer(
        ClaimStore store,
        RecordingLogger log,
        TimeSpan safetyPoll,
        int executors = Executors,
        IWorkerWakeup? wakeup = null,
        ActaMetrics? metrics = null,
        int maxClaim = int.MaxValue
    )
    {
        var context = new WorkerContext(new WorkerRegistration(Namespace, null, null, new("default", []), []));
        context.NamespaceId = 1;
        context.WorkerId = 1;
        var options = new JobsOptions
        {
            MaxConcurrentExecutors = executors,
            Advanced =
            {
                SafetyPollInterval = safetyPoll,
                // No second-long pause after a failed claim: these tests run on the real clock.
                MinFailedPollBackoff = TimeSpan.Zero,
            },
        };
        var registry = new InFlightJobRegistry(options);
        return (
            new WorkerClaimer(store.Execution(), options, context, registry, wakeup ?? new IdleWakeup(), log, metrics, maxClaim),
            registry
        );
    }

    private static async Task WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail("Timed out waiting for the claim loop to log its backoff and retry.");
            }
            await Task.Delay(10);
        }
    }

    /// <summary>The real execution group over a session whose claim answers the rows the script returns.</summary>
    internal sealed class ClaimStore(Func<CancellationToken, IReadOnlyList<ClaimJobsRow>> onClaim)
    {
        private readonly List<int> _limits = [];
        private readonly List<byte?> _bands = [];
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public IReadOnlyList<int> Limits
        {
            get
            {
                lock (_limits)
                {
                    return [.. _limits];
                }
            }
        }

        /// <summary>The band each claim was limited to, null for a claim of every band.</summary>
        public IReadOnlyList<byte?> Bands
        {
            get
            {
                lock (_limits)
                {
                    return [.. _bands];
                }
            }
        }

        public ExecutionOperations Execution() => new ScriptedSession(
                (call, ct) =>
                {
                    if (call.Stem != "ClaimJobs")
                    {
                        throw new NotSupportedException(call.Stem);
                    }

                    Interlocked.Increment(ref _calls);
                    lock (_limits)
                    {
                        _limits.Add(call.Get(ActaSchema.Sql.ClaimLimit));
                        _bands.Add(call.Get(ActaSchema.Sql.ClaimFromPriority));
                    }
                    return Task.FromResult<object?>(onClaim(ct));
                }
            ).Services().GetRequiredService<ExecutionOperations>();
    }

    /// <summary>
    /// Wakes the loop at once each time it goes to sleep, calling <paramref name="onSleep"/> first with the sleep the loop
    /// asked for when one is given.
    /// </summary>
    internal sealed class IdleWakeup(Action<TimeSpan>? onSleep = null) : IWorkerWakeup
    {
        public ValueTask WakeAsync(WorkerWakeupChannel channel, WorkerWakeupReason reason, CancellationToken ct = default) =>
            ValueTask.CompletedTask;

        public ValueTask<WorkerWakeupWaitStatus> WaitAsync(WorkerWakeupChannel channel, TimeSpan timeout, CancellationToken ct)
        {
            onSleep?.Invoke(timeout);
            return ValueTask.FromResult(WorkerWakeupWaitStatus.TimedOut);
        }
    }

    internal sealed class RecordingLogger : ILogger
    {
        private readonly List<Entry> _entries = [];

        public IReadOnlyList<Entry> Entries
        {
            get
            {
                lock (_entries)
                {
                    return [.. _entries];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            lock (_entries)
            {
                _entries.Add(new Entry(logLevel, formatter(state, exception)));
            }
        }

        public sealed record Entry(LogLevel Level, string Message);
    }
}
