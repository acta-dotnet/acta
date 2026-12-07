using System.Diagnostics;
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
    public async Task A_full_claim_arms_prefetch_and_a_short_claim_disarms_it()
    {
        using var cts = new CancellationTokenSource();
        var calls = 0;
        var store = new ClaimStore(_ =>
        {
            var n = Interlocked.Increment(ref calls);
            if (n == 1)
            {
                return [ClaimRow(1), ClaimRow(2)];
            }
            cts.Cancel();
            return [];
        });
        var (claimer, registry) = Claimer(store, new RecordingLogger(), TimeSpan.FromMinutes(10), executors: 2, prefetchSlots: 2);
        registry.RecordHandlerDuration(Stopwatch.Frequency / 2000);

        await claimer.RunAsync(cts.Token, cts.Token).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.Equal([2, 2], store.Limits);
        Assert.Equal(2, registry.Claimed.Reader.Count);
        Assert.Equal(0, registry.Permits.CurrentCount);
    }

    [Fact]
    public async Task Default_prefetch_zero_never_claims_beyond_free_executors_even_for_fast_handlers()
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

        // Default JobsOptions has PrefetchSlots = 0: even fast handlers must never over-claim past free executors.
        var (claimer, registry) = Claimer(store, new RecordingLogger(), TimeSpan.FromMinutes(10), executors: 2);
        registry.RecordHandlerDuration(Stopwatch.Frequency / 2000);

        var run = claimer.RunAsync(cts.Token, cts.Token);
        var job1 = await registry.Claimed.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        var job2 = await registry.Claimed.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);

        await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
        Assert.Equal(1, store.Calls);
        Assert.Equal(0, registry.MaxPrefetch);
        Assert.Equal(0, registry.Permits.CurrentCount);
        Assert.False(job1.IsPrefetched);
        Assert.False(job2.IsPrefetched);

        // Only after an executor frees a baseline permit does the claimer issue the next claim (for 1 slot).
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
    public async Task PrefetchSlots_caps_prefetch_and_sweeps_stale_rows_during_empty_claim_sleep()
    {
        var ct = TestContext.Current.CancellationToken;
        using var cts = new CancellationTokenSource();
        var emptyClaimReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var store = new ClaimStore(_ =>
        {
            var n = Interlocked.Increment(ref calls);
            if (n == 1)
            {
                return [ClaimRow(1), ClaimRow(2)];
            }
            if (n == 2)
            {
                return [ClaimRow(3)];
            }
            emptyClaimReached.TrySetResult();
            return [];
        });

        // Cap prefetch at 1 below executors=2, and use a 10m safety poll: when an empty claim runs while prefetched
        // job 3 is still buffered, the idle sleep must clamp to the dwell window and hand job 3 back instead of sleeping 10m.
        var (claimer, registry) = Claimer(
            store,
            new RecordingLogger(),
            TimeSpan.FromMinutes(10),
            executors: 2,
            prefetchSlots: 1,
            prefetchHandBackDwell: TimeSpan.FromMilliseconds(120)
        );
        registry.RecordHandlerDuration(Stopwatch.Frequency / 2000);

        var run = claimer.RunAsync(cts.Token, cts.Token);
        var busy1 = await registry.Claimed.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        var busy2 = await registry.Claimed.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);

        // Wait until the 1-slot prefetch (job 3) is buffered, then free/reclaim once so claim #3 returns empty while job 3 sits buffered.
        await WaitUntil(() => store.Calls >= 2 && registry.Claimed.Reader.Count == 1, TimeSpan.FromSeconds(10));
        Assert.Equal([2, 1], store.Limits);

        // Free one baseline slot -> claim #3 asks for 1 and returns empty -> claimer enters empty-claim sleep while job 3 stays buffered.
        registry.Remove(busy1);
        await emptyClaimReached.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        var handedBack = await registry.Completed.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
        cts.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(3L, handedBack.Claim.JobId);
        Assert.True(handedBack.IsPrefetched);
        Assert.Equal(CompletionKind.Rescheduled, handedBack.Completion?.Outcome);
        registry.Remove(busy2);
        registry.Remove(handedBack);
    }

    [Fact]
    public async Task A_slow_or_unobserved_handler_suppresses_prefetch_without_handback_thrash()
    {
        var ct = TestContext.Current.CancellationToken;

        // Before any fast handler has completed (HandlerEmaTicks == -1), a full claim must not arm speculative prefetch.
        using (var cts = new CancellationTokenSource())
        {
            var store = new ClaimStore(_ =>
            {
                cts.Cancel();
                return [ClaimRow(1), ClaimRow(2)];
            });
            var (claimer, registry) = Claimer(store, new RecordingLogger(), TimeSpan.FromMinutes(10), executors: 2, prefetchSlots: 2);

            await claimer.RunAsync(cts.Token, cts.Token).WaitAsync(TimeSpan.FromSeconds(30), ct);

            Assert.Equal([2], store.Limits);
            Assert.Equal(2, registry.Claimed.Reader.Count);
            Assert.Equal(0, registry.Permits.CurrentCount);
        }

        // Once slow handlers (>50ms) are observed, repeated full claims stay bounded to baseline executors with zero hand-backs.
        using (var cts = new CancellationTokenSource())
        {
            var calls = 0;
            var secondClaimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var store = new ClaimStore(_ =>
            {
                var n = Interlocked.Increment(ref calls);
                if (n == 1)
                {
                    return [ClaimRow(10), ClaimRow(11)];
                }
                secondClaimed.TrySetResult();
                cts.Cancel();
                return [ClaimRow(12)];
            });
            var (claimer, registry) = Claimer(
                store,
                new RecordingLogger(),
                TimeSpan.FromMinutes(10),
                executors: 2,
                prefetchSlots: 2,
                prefetchHandBackDwell: TimeSpan.FromMilliseconds(100)
            );
            registry.RecordHandlerDuration(Stopwatch.Frequency * 3);

            var run = claimer.RunAsync(cts.Token, cts.Token);
            var job10 = await registry.Claimed.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
            var job11 = await registry.Claimed.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.Equal(1, store.Calls);
            Assert.Equal(0, registry.Permits.CurrentCount);

            // Completing one slow job must claim only that 1 baseline slot, never arming prefetch.
            registry.Remove(job10);
            await secondClaimed.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await run.WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.Equal([2, 1], store.Limits);
            Assert.Equal(0, registry.Completed.Reader.Count);
            Assert.Equal(0, registry.Permits.CurrentCount);
            registry.Remove(job11);
            while (registry.Claimed.Reader.TryRead(out var remaining))
            {
                registry.Remove(remaining);
            }
        }
    }

    [Fact]
    public async Task Stale_prefetched_claims_are_handed_back_when_executors_stay_saturated()
    {
        var ct = TestContext.Current.CancellationToken;
        using var cts = new CancellationTokenSource();
        var calls = 0;
        var secondClaimReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new ClaimStore(_ =>
        {
            var n = Interlocked.Increment(ref calls);
            if (n == 1)
            {
                return [ClaimRow(1), ClaimRow(2)];
            }
            if (n == 2)
            {
                secondClaimReturned.TrySetResult();
                return [ClaimRow(3), ClaimRow(4)];
            }
            return [];
        });
        var (claimer, registry) = Claimer(
            store,
            new RecordingLogger(),
            TimeSpan.FromMinutes(10),
            executors: 2,
            prefetchSlots: 2,
            prefetchHandBackDwell: TimeSpan.FromMilliseconds(150)
        );
        registry.RecordHandlerDuration(Stopwatch.Frequency / 2000);

        var run = claimer.RunAsync(cts.Token, cts.Token);
        await secondClaimReturned.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        // Simulate both baseline executors picking up jobs 1 and 2 and staying busy while prefetched jobs 3 and 4 sit buffered.
        var busy1 = await registry.Claimed.Reader.ReadAsync(ct);
        var busy2 = await registry.Claimed.Reader.ReadAsync(ct);
        Assert.False(busy1.IsPrefetched);
        Assert.False(busy2.IsPrefetched);

        // Once the hand-back dwell elapses with no executor freeing, the claimer sweeps the prefetched rows back to Ready.
        var handedBack1 = await registry.Completed.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
        var handedBack2 = await registry.Completed.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);

        cts.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal([3L, 4L], new[] { handedBack1.Claim.JobId, handedBack2.Claim.JobId }.Order().ToArray());
        Assert.All(new[] { handedBack1, handedBack2 }, entry =>
        {
            Assert.True(entry.IsPrefetched);
            Assert.Null(entry.Descriptor);
            Assert.Equal(InFlightJobState.Finalizing, entry.State);
            Assert.Equal(CompletionKind.Rescheduled, entry.Completion?.Outcome);
            Assert.Equal(0, entry.Completion?.RescheduleDelaySeconds);
        });
        Assert.Equal(0, registry.Claimed.Reader.Count);
        Assert.Equal(0, registry.Permits.CurrentCount);
        Assert.Equal(2, store.Calls);
        registry.Remove(busy1);
        registry.Remove(busy2);
        registry.Remove(handedBack1);
        registry.Remove(handedBack2);
    }

    [Fact]
    public async Task Brief_saturation_keeps_buffered_prefetch_intact_before_handback_dwell()
    {
        var ct = TestContext.Current.CancellationToken;
        using var cts = new CancellationTokenSource();
        var calls = 0;
        var secondClaimReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new ClaimStore(_ =>
        {
            var n = Interlocked.Increment(ref calls);
            if (n == 1)
            {
                return [ClaimRow(1), ClaimRow(2)];
            }
            if (n == 2)
            {
                secondClaimReturned.TrySetResult();
                return [ClaimRow(3), ClaimRow(4)];
            }
            return [];
        });
        // Default 2s hand-back threshold: a 200ms saturation burst must NOT hand back prefetched rows or bump execution_number.
        var (claimer, registry) = Claimer(store, new RecordingLogger(), TimeSpan.FromMinutes(10), executors: 2, prefetchSlots: 2);
        registry.RecordHandlerDuration(Stopwatch.Frequency / 2000);

        var run = claimer.RunAsync(cts.Token, cts.Token);
        await secondClaimReturned.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        var busy1 = await registry.Claimed.Reader.ReadAsync(ct);
        var busy2 = await registry.Claimed.Reader.ReadAsync(ct);
        await Task.Delay(TimeSpan.FromMilliseconds(200), ct);

        cts.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal(0, registry.Completed.Reader.Count);
        Assert.Equal(2, registry.Claimed.Reader.Count);
        Assert.Equal(2, store.Calls);
        registry.Remove(busy1);
        registry.Remove(busy2);
        while (registry.Claimed.Reader.TryRead(out var remaining))
        {
            registry.Remove(remaining);
        }
    }

    [Fact]
    public async Task Buffered_prefetch_coalesces_permits_before_issuing_next_claim()
    {
        var ct = TestContext.Current.CancellationToken;
        using var cts = new CancellationTokenSource();
        var calls = 0;
        var secondClaimReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdClaimStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new ClaimStore(_ =>
        {
            var n = Interlocked.Increment(ref calls);
            if (n == 1)
            {
                return Enumerable.Range(1, 8).Select(id => ClaimRow(id)).ToArray();
            }
            if (n == 2)
            {
                secondClaimReturned.TrySetResult();
                return Enumerable.Range(9, 8).Select(id => ClaimRow(id)).ToArray();
            }
            thirdClaimStarted.TrySetResult();
            cts.Cancel();
            return [];
        });
        var (claimer, registry) = Claimer(store, new RecordingLogger(), TimeSpan.FromMinutes(10), executors: 8, prefetchSlots: 8);
        registry.RecordHandlerDuration(Stopwatch.Frequency / 5000);

        var run = claimer.RunAsync(cts.Token, cts.Token);
        await secondClaimReturned.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        // Consume the 8 baseline jobs while keeping all 8 prefetched jobs buffered in Claimed.
        var baseline = new InFlightJob[8];
        for (var i = 0; i < baseline.Length; i++)
        {
            baseline[i] = await registry.Claimed.Reader.ReadAsync(ct);
        }
        Assert.Equal(8, registry.Claimed.Reader.Count);

        // Releasing fewer than prefetchArmed/2 (4) permits while buffered claims remain must coalesce rather than fire tiny claims.
        for (var i = 0; i < 3; i++)
        {
            registry.Remove(baseline[i]);
        }
        await Task.Delay(TimeSpan.FromMilliseconds(30), ct);
        Assert.Equal(2, store.Calls);

        // Releasing the 4th permit hits minBatch = 4 and immediately fires one coalesced claim of size 4.
        registry.Remove(baseline[3]);
        await thirdClaimStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        await run.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal([8, 8, 4], store.Limits);
        for (var i = 4; i < baseline.Length; i++)
        {
            registry.Remove(baseline[i]);
        }
        while (registry.Claimed.Reader.TryRead(out var remaining))
        {
            registry.Remove(remaining);
        }
    }

    private static ClaimJobsRow ClaimRow(long jobId) =>
        new(
            JobId: jobId,
            DefinitionId: 1,
            ExecutionNumber: 1,
            IdempotencyKey: null,
            JobKindCode: JobKindCode.Ordinary,
            CorrelationKey: null,
            ConcurrencyKey: null,
            InputFormatId: 0,
            Input: null,
            NextRunAtUtc: DateTime.UtcNow,
            CreatedAtUtc: DateTime.UtcNow,
            FailureCount: 0,
            JobRef: JobRef.New(),
            TenantId: null,
            DbNowUtc: DateTime.UtcNow,
            NextReadyAtUtc: null,
            LaneId: null,
            ParentJobId: null,
            ScheduleId: null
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

    [Fact]
    public void A_full_claim_starts_the_next_one_a_margin_behind_its_latest_due_instant()
    {
        var latest = new DateTime(2026, 10, 16, 12, 0, 1, DateTimeKind.Utc);
        ClaimedJob[] claimed = [Claimed(latest.AddMilliseconds(-500)), Claimed(latest), Claimed(latest.AddMilliseconds(-200))];

        Assert.Equal(latest.AddMilliseconds(-100), WorkerClaimer.NextClaimFrom(claimed, asked: 3));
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
    [InlineData(149, false)]
    [InlineData(150, true)]
    [InlineData(1000, true)]
    public void A_claim_behind_a_full_one_returns_to_the_head_each_interval(int sinceHeadClaimMs, bool fromHead)
    {
        var watermark = new DateTime(2026, 10, 16, 12, 0, 0, DateTimeKind.Utc);

        Assert.Equal(fromHead, WorkerClaimer.ClaimsFromHead(watermark, TimeSpan.FromMilliseconds(sinceHeadClaimMs)));
    }

    [Fact(DisplayName = "A claim with no watermark starts at each band's head however recently one did")]
    public void A_claim_with_no_watermark_starts_at_the_head()
    {
        Assert.True(WorkerClaimer.ClaimsFromHead(null, TimeSpan.Zero));
    }

    private static ClaimedJob Claimed(DateTime due) =>
        new(
            JobId: 1,
            JobRef: JobRef.New(),
            DefinitionId: 1,
            TenantId: null,
            ExecutionNumber: 1,
            CorrelationKey: null,
            ConcurrencyKey: null,
            InputFormatId: 0,
            Input: ReadOnlyMemory<byte>.Empty,
            NextRunAtUtc: due,
            CreatedAtUtc: due,
            FailureCount: 0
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
        int prefetchSlots = 0,
        TimeSpan? prefetchHandBackDwell = null
    )
    {
        var context = new WorkerContext(new WorkerRegistration(Namespace, null, null, new("default", []), []));
        context.NamespaceId = 1;
        context.WorkerId = 1;
        var options = new JobsOptions
        {
            MaxConcurrentExecutors = executors,
            Advanced = { SafetyPollInterval = safetyPoll, PrefetchSlots = prefetchSlots },
        };
        var registry = new InFlightJobRegistry(options);
        return (
            new WorkerClaimer(
                store.Execution(),
                options,
                context,
                registry,
                new IdleWakeup(),
                log,
                prefetchHandBackDwell: prefetchHandBackDwell
            ),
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
                    }
                    return Task.FromResult<object?>(onClaim(ct));
                }
            ).Services().GetRequiredService<ExecutionOperations>();
    }

    internal sealed class IdleWakeup : IWorkerWakeup
    {
        public ValueTask WakeAsync(WorkerWakeupChannel channel, WorkerWakeupReason reason, CancellationToken ct = default) =>
            ValueTask.CompletedTask;

        public ValueTask<WorkerWakeupWaitStatus> WaitAsync(WorkerWakeupChannel channel, TimeSpan timeout, CancellationToken ct) =>
            ValueTask.FromResult(WorkerWakeupWaitStatus.TimedOut);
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
