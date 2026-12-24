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
        // A claim starts what it claims, so it asks for a row per free executor.
        using var cts = new CancellationTokenSource();
        var store = new ClaimStore(_ =>
        {
            cts.Cancel();
            return [];
        });
        var (claimer, _) = Claimer(store, new RecordingLogger(), TimeSpan.FromMinutes(10), executors: 4);

        await claimer.RunAsync(cts.Token, cts.Token).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.Equal([4], store.Limits);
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
    public async Task A_claim_waits_for_a_free_executor_however_fast_the_handlers_are()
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
        registry.RecordHandlerDuration(Stopwatch.Frequency / 2000);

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

    [Fact(
        DisplayName = "After a window in which every claim came back full the executors double, and a doubling that finishes more is followed by the next, up to the most"
    )]
    public void Full_claims_double_the_executors_up_to_the_most()
    {
        var (claimer, registry) = Claimer(Idle(), new RecordingLogger(), TimeSpan.FromMinutes(10), executors: 6, initialExecutors: 2);
        var now = Stopwatch.GetTimestamp();

        claimer.AdjustExecutors(fullClaim: true, now + Stopwatch.Frequency);
        Assert.Equal(2, claimer.Executors);

        EndWindow(claimer, registry, ref now, finished: 10);
        Assert.Equal(4, claimer.Executors);
        EndWindow(claimer, registry, ref now, finished: 30);
        Assert.Equal(6, claimer.Executors);
        EndWindow(claimer, registry, ref now, finished: 90);

        Assert.Equal(6, claimer.Executors);
        Assert.Equal(6, registry.Permits.CurrentCount);
    }

    [Fact]
    public void One_short_claim_in_a_window_keeps_the_executors()
    {
        var (claimer, registry) = Claimer(Idle(), new RecordingLogger(), TimeSpan.FromMinutes(10), executors: 8, initialExecutors: 2);
        var now = Stopwatch.GetTimestamp();

        claimer.AdjustExecutors(fullClaim: false, now + Stopwatch.Frequency);
        EndWindow(claimer, registry, ref now, finished: 10);
        Assert.Equal(2, claimer.Executors);

        EndWindow(claimer, registry, ref now, finished: 10);
        Assert.Equal(4, claimer.Executors);
    }

    [Fact(
        DisplayName = "A doubling that does not finish a fifth more handlers a second is taken back, and the next one waits five windows, then ten"
    )]
    public void A_doubling_that_finishes_no_more_is_taken_back_and_the_next_one_waits()
    {
        var (claimer, registry) = Claimer(Idle(), new RecordingLogger(), TimeSpan.FromMinutes(10), executors: 8, initialExecutors: 2);
        var now = Stopwatch.GetTimestamp();

        EndWindow(claimer, registry, ref now, finished: 30);
        Assert.Equal(4, claimer.Executors);
        foreach (var waitWindows in new[] { 5, 10 })
        {
            EndWindow(claimer, registry, ref now, finished: 30);
            Assert.Equal(2, claimer.Executors);
            for (var window = 1; window < waitWindows; window++)
            {
                EndWindow(claimer, registry, ref now, finished: 30);
                Assert.Equal(2, claimer.Executors);
            }
            EndWindow(claimer, registry, ref now, finished: 30);
            Assert.Equal(4, claimer.Executors);
        }
    }

    [Fact]
    public void A_doubling_that_is_kept_returns_the_wait_to_five_windows()
    {
        var (claimer, registry) = Claimer(Idle(), new RecordingLogger(), TimeSpan.FromMinutes(10), executors: 16, initialExecutors: 2);
        var now = Stopwatch.GetTimestamp();
        EndWindow(claimer, registry, ref now, finished: 30);
        EndWindow(claimer, registry, ref now, finished: 30);
        for (var window = 1; window <= 5; window++)
        {
            EndWindow(claimer, registry, ref now, finished: 30);
        }
        Assert.Equal(4, claimer.Executors);

        // Four executors finish twice as much, so they stay and eight are tried; eight finish no more.
        EndWindow(claimer, registry, ref now, finished: 60);
        Assert.Equal(8, claimer.Executors);
        EndWindow(claimer, registry, ref now, finished: 60);
        Assert.Equal(4, claimer.Executors);

        for (var window = 1; window < 5; window++)
        {
            EndWindow(claimer, registry, ref now, finished: 60);
            Assert.Equal(4, claimer.Executors);
        }
        EndWindow(claimer, registry, ref now, finished: 60);
        Assert.Equal(8, claimer.Executors);
    }

    [Fact(DisplayName = "Each change of executors logs one line: a doubling at Debug, one taken back at Information")]
    public void Each_change_of_executors_logs_one_line()
    {
        var log = new RecordingLogger();
        var (claimer, registry) = Claimer(Idle(), log, TimeSpan.FromMinutes(10), executors: 8, initialExecutors: 2);
        var now = Stopwatch.GetTimestamp();

        EndWindow(claimer, registry, ref now, finished: 30);
        EndWindow(claimer, registry, ref now, finished: 30);

        Assert.Collection(
            log.Entries,
            doubled =>
            {
                Assert.Equal(LogLevel.Debug, doubled.Level);
                Assert.Contains("(orders) changed its executors (2 to 4 of at most 8:", doubled.Message, StringComparison.Ordinal);
            },
            takenBack =>
            {
                Assert.Equal(LogLevel.Information, takenBack.Level);
                Assert.Contains("(orders) changed its executors (4 to 2 of at most 8:", takenBack.Message, StringComparison.Ordinal);
            }
        );
    }

    [Fact]
    public void A_worker_given_fixed_min_and_max_keeps_its_number()
    {
        var log = new RecordingLogger();
        var (claimer, registry) = Claimer(Idle(), log, TimeSpan.FromMinutes(10), executors: 4, initialExecutors: 4);
        var now = Stopwatch.GetTimestamp();

        EndWindow(claimer, registry, ref now, finished: 10);
        EndWindow(claimer, registry, ref now, finished: 30);

        Assert.Equal(4, claimer.Executors);
        Assert.Equal(4, registry.Permits.CurrentCount);
        Assert.Empty(log.Entries);
    }

    [Fact(DisplayName = "A worker below its most with no free executor says so once, and again only after it found nothing to claim")]
    public async Task A_worker_with_no_free_executor_says_so_once_until_it_finds_nothing_to_claim()
    {
        var ct = TestContext.Current.CancellationToken;
        var guard = TimeSpan.FromSeconds(30);
        using var cts = new CancellationTokenSource();
        var log = new RecordingLogger();
        var notice = TimeSpan.FromMilliseconds(20);
        // While there is work every claim comes back full, whatever the worker asks for; the loop's idle sleep brings
        // the work back, so one claim finds nothing.
        var work = true;
        long jobId = 0;
        ClaimStore store = null!;
        store = new ClaimStore(_ =>
            Volatile.Read(ref work)
                ? [.. Enumerable.Range(0, store.Limits[^1]).Select(_ => ClaimRow(Interlocked.Increment(ref jobId)))]
                : []
        );
        var wakeup = new IdleWakeup(_ => Volatile.Write(ref work, true));
        var (claimer, registry) = Claimer(store, log, TimeSpan.FromMinutes(10), 1024, wakeup, initialExecutors: 2, busyNotice: notice);
        int Warnings() => log.Entries.Count(e => e.Level == LogLevel.Warning);
        void FreeOneExecutor()
        {
            Assert.True(registry.Claimed.Reader.TryRead(out var claimed));
            registry.Remove(claimed);
        }

        var run = claimer.RunAsync(cts.Token, cts.Token);
        await WaitUntil(() => Warnings() == 1, guard);
        var executors = claimer.Executors;

        // A claim that takes a job leaves the warning said.
        var calls = store.Calls;
        FreeOneExecutor();
        await WaitUntil(() => store.Calls > calls, guard);
        await SpecWaits.OutlastAsync(notice * 5, ct);
        Assert.Equal(1, Warnings());

        // A claim that finds nothing arms it again.
        Volatile.Write(ref work, false);
        FreeOneExecutor();
        await WaitUntil(() => Warnings() == 2, guard);
        cts.Cancel();
        await run.WaitAsync(guard, ct);

        var warning = log.Entries.First(e => e.Level == LogLevel.Warning);
        Assert.Contains(
            $"(orders) has had no free executor for 20ms ({executors} of at most 1024 executors)",
            warning.Message,
            StringComparison.Ordinal
        );
        Assert.Contains("JobsOptions.MinConcurrentExecutors", warning.Message, StringComparison.Ordinal);
        while (registry.Claimed.Reader.TryRead(out var left))
        {
            registry.Remove(left);
        }
    }

    [Fact(DisplayName = "A worker at its most with no free executor logs nothing: it has no executor to add")]
    public async Task A_worker_at_its_most_with_no_free_executor_logs_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        using var cts = new CancellationTokenSource();
        var log = new RecordingLogger();
        var store = new ClaimStore(_ => [ClaimRow(1), ClaimRow(2)]);
        var notice = TimeSpan.FromMilliseconds(1);
        var (claimer, registry) = Claimer(store, log, TimeSpan.FromMinutes(10), executors: 2, busyNotice: notice);

        var run = claimer.RunAsync(cts.Token, cts.Token);
        await registry.Claimed.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), ct);
        // Long enough for a notice armed by mistake to be written.
        await SpecWaits.OutlastAsync(notice * 50, ct);
        cts.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.DoesNotContain(log.Entries, e => e.Level == LogLevel.Warning);
        Assert.Equal(1, store.Calls);
    }

    [Theory(DisplayName = "The notice is its floor, or two handler runs when that is longer")]
    [InlineData(-1, 10)]
    [InlineData(0, 10)]
    [InlineData(4, 10)]
    [InlineData(30, 60)]
    public void The_busy_notice_is_its_floor_or_two_handler_runs(int handlerSeconds, int noticeSeconds) =>
        Assert.Equal(
            TimeSpan.FromSeconds(noticeSeconds),
            WorkerClaimer.BusyNotice(TimeSpan.FromSeconds(10), handlerSeconds * Stopwatch.Frequency)
        );

    [Fact(DisplayName = "Handlers that run for weeks leave a notice the semaphore still takes")]
    public void The_busy_notice_is_never_more_than_a_semaphore_waits() =>
        Assert.Equal(
            TimeSpan.FromMilliseconds(int.MaxValue),
            WorkerClaimer.BusyNotice(TimeSpan.FromSeconds(10), TimeSpan.FromDays(30).Ticks / TimeSpan.TicksPerSecond * Stopwatch.Frequency)
        );

    [Fact]
    public void Lowering_only_MaxConcurrentExecutors_clamps_effective_minimum_to_ceiling()
    {
        var context = new WorkerContext(new WorkerRegistration(Namespace, null, null, new("default", []), []));
        var options = new JobsOptions { MaxConcurrentExecutors = 4 };
        var registry = new InFlightJobRegistry(options);
        var claimer = new WorkerClaimer(Idle().Execution(), options, context, registry, new IdleWakeup(), new RecordingLogger());

        Assert.Equal(4, claimer.Executors);
        Assert.Equal(4, registry.Permits.CurrentCount);
    }

    [Fact]
    public async Task After_a_doubling_is_taken_back_a_claim_asks_for_the_executors_before_it()
    {
        // The permits the doubling released are swallowed before the claim counts the free ones.
        using var cts = new CancellationTokenSource();
        var store = new ClaimStore(_ =>
        {
            cts.Cancel();
            return [];
        });
        var (claimer, registry) = Claimer(store, new RecordingLogger(), TimeSpan.FromMinutes(10), executors: 8, initialExecutors: 2);
        var now = Stopwatch.GetTimestamp();
        EndWindow(claimer, registry, ref now, finished: 30);
        EndWindow(claimer, registry, ref now, finished: 30);

        await claimer.RunAsync(cts.Token, cts.Token).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.Equal([2], store.Limits);
        Assert.Equal(2, registry.Permits.CurrentCount);
    }

    [Fact]
    public async Task A_worker_that_runs_out_of_work_returns_to_its_initial_executors()
    {
        using var cts = new CancellationTokenSource();
        var calls = 0;
        var store = new ClaimStore(_ =>
        {
            if (Interlocked.Increment(ref calls) == 2)
            {
                cts.Cancel();
            }
            return [];
        });
        var (claimer, registry) = Claimer(store, new RecordingLogger(), TimeSpan.FromMinutes(10), executors: 8, initialExecutors: 2);
        var now = Stopwatch.GetTimestamp();
        EndWindow(claimer, registry, ref now, finished: 30);

        await claimer.RunAsync(cts.Token, cts.Token).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.Equal([4, 2], store.Limits);
        Assert.Equal(2, claimer.Executors);
    }

    private static ClaimStore Idle() => new(_ => []);

    /// <summary>
    /// Ends a three-second window in which <paramref name="finished"/> handlers finished and every claim came back
    /// <paramref name="full"/>.
    /// </summary>
    private static void EndWindow(WorkerClaimer claimer, InFlightJobRegistry registry, ref long now, int finished, bool full = true)
    {
        for (var i = 0; i < finished; i++)
        {
            registry.RecordHandlerDuration(Stopwatch.Frequency / 1000);
        }
        now += Stopwatch.Frequency * 3;
        claimer.AdjustExecutors(full, now);
    }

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

    // The executor is null: these arms claim no row, so a null is the strongest statement that nothing runs.
    private static (WorkerClaimer Claimer, InFlightJobRegistry Registry) Claimer(
        ClaimStore store,
        RecordingLogger log,
        TimeSpan safetyPoll,
        int executors = Executors,
        IWorkerWakeup? wakeup = null,
        int? initialExecutors = null,
        ActaMetrics? metrics = null,
        TimeSpan? busyNotice = null
    )
    {
        var context = new WorkerContext(new WorkerRegistration(Namespace, null, null, new("default", []), []));
        context.NamespaceId = 1;
        context.WorkerId = 1;
        var options = new JobsOptions
        {
            MaxConcurrentExecutors = executors,
            MinConcurrentExecutors = initialExecutors ?? executors,
            Advanced =
            {
                SafetyPollInterval = safetyPoll,
                // No second-long pause after a failed claim: these tests run on the real clock.
                MinFailedPollBackoff = TimeSpan.Zero,
            },
        };
        if (busyNotice is { } notice)
        {
            options.ExecutorsBusyNotice = notice;
        }

        var registry = new InFlightJobRegistry(options);
        return (new WorkerClaimer(store.Execution(), options, context, registry, wakeup ?? new IdleWakeup(), log, metrics), registry);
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
