using System.Diagnostics;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Acta.Tests.Runtime;

/// <summary>
/// The failure arms of the loop that keeps an attempt alive: the worker heartbeat, which renews its job lease and
/// held locks and re-arms its lease deadline. Its single ticks are pinned elsewhere
/// (<see cref="WorkerHeartbeatLeaseRunwayTests"/> for what one tick decides,
/// <see cref="LoopTickCancellationFilterTests"/> for the stray-cancellation filter); what is pinned here
/// is the loop around the tick. The task is awaited by the runtime host, so a tick failure that escapes
/// <c>RunAsync</c> does not stop one renewal - it faults the host's <c>WhenAll</c> and takes the worker
/// down, at exactly the moment (a database blip) the heartbeat exists to survive.
/// </summary>
/// <remarks>
/// The heartbeat already absorbs a store fault inside its own tick while the token is live, so the way
/// a fault reaches the loop's arms is the shutdown window: the call cancels the loop's token and then
/// fails rather than cancelling cleanly, which is what a connection torn down under a running query
/// looks like. The store here does exactly that, deterministically, with no timing dependence.
/// </remarks>
public sealed class RenewalLoopFailureArmTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan Unit = Interval / 20;
    private static readonly Exception Outage = new InvalidOperationException("synthetic database outage");
    private const int LeaseTtlSeconds = 80;

    private static IOptions<JobsOptions> LoopOptions() =>
        Options.Create(new JobsOptions { Advanced = { HeartbeatInterval = Interval, LeaseTtlSeconds = LeaseTtlSeconds } });

    private static readonly WorkerRegistration Registration = new("orders", null, null, new("default", []), []);

    [Fact]
    public async Task A_periodic_worker_heartbeat_tick_that_fails_is_logged_as_retrying_next_tick()
    {
        // The batched job-lease renewal is what keeps every row this worker owns out of reach of
        // recovery. Its periodic arm carries a different message from the startup arm for the same
        // reason as the lock loop, and it must not escape the loop.
        var context = HeartbeatContext();
        using var cts = new CancellationTokenSource();
        var log = new RecordingLogger();
        var heartbeat = new WorkerHeartbeat(
            ScriptedWorkerStore(cts, failOn: 3, new InvalidOperationException("synthetic connection torn down")),
            ScriptedSession.Unreachable.GetRequiredService<DefinitionsOperations>(),
            LoopOptions(),
            context,
            new InFlightJobRegistry(new JobsOptions()),
            recoveryPass: null!,
            log
        );

        await heartbeat.RunAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        var error = Assert.Single(log.Errors);
        Assert.Contains("heartbeat tick failed; retrying next tick", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_periodic_worker_heartbeat_tick_cancelled_by_shutdown_leaves_without_an_error()
    {
        var context = HeartbeatContext();
        using var cts = new CancellationTokenSource();
        var log = new RecordingLogger();
        var heartbeat = new WorkerHeartbeat(
            ScriptedWorkerStore(cts, failOn: 3, cancellation: true),
            ScriptedSession.Unreachable.GetRequiredService<DefinitionsOperations>(),
            LoopOptions(),
            context,
            new InFlightJobRegistry(new JobsOptions()),
            recoveryPass: null!,
            log
        );

        await heartbeat.RunAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.Empty(log.Errors);
    }

    [Fact]
    public async Task A_shutdown_that_lands_before_the_first_worker_heartbeat_tick_is_not_an_error()
    {
        // The startup tick stamps last_seen immediately rather than waiting out the first interval, so it
        // is the tick most likely to collide with a stop during a fast restart loop. That collision is
        // routine and must leave no error behind.
        var context = HeartbeatContext();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var log = new RecordingLogger();
        var heartbeat = new WorkerHeartbeat(
            ScriptedWorkerStore(cts, failOn: 0, cancellation: true),
            ScriptedSession.Unreachable.GetRequiredService<DefinitionsOperations>(),
            LoopOptions(),
            context,
            new InFlightJobRegistry(new JobsOptions()),
            recoveryPass: null!,
            log
        );

        await heartbeat.RunAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.Empty(log.Errors);
    }

    [Fact]
    public async Task An_outage_that_fails_every_beat_cancels_the_attempt_by_its_deadline_while_the_loop_beats_on()
    {
        // Nothing but the heartbeat moves a deadline and nothing watches it, so a loop whose every call fails must
        // neither end nor hold the attempt open: the deadline alone stops the handler before its lease can lapse.
        var context = HeartbeatContext();
        var registry = new InFlightJobRegistry(new JobsOptions());
        using var entry = WorkerHeartbeatLeaseRunwayTests.Entry(1, leaseRunway: TimeSpan.FromMilliseconds(100));
        registry.TryAdd(entry);
        var heartbeat = new WorkerHeartbeat(
            new ScriptedSession(_ => throw new InvalidOperationException("synthetic database outage"))
                .Services()
                .GetRequiredService<WorkersOperations>(),
            ScriptedSession.Unreachable.GetRequiredService<DefinitionsOperations>(),
            LoopOptions(),
            context,
            registry,
            recoveryPass: null!,
            new RecordingLogger()
        );

        using var cts = new CancellationTokenSource();
        var running = heartbeat.RunAsync(cts.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Delay(TimeSpan.FromSeconds(30), entry.AttemptToken));
        Assert.False(running.IsCompleted);
        await cts.CancelAsync();
        await running.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Beats_start_on_the_quarter_while_the_store_does_not_answer_and_an_interval_after_an_answered_start()
    {
        var catalogChanged = new ExtendWorkerLeasesRow(
            JobId: null,
            ExecutionNumber: null,
            HoldToken: null,
            Renewed: false,
            DateTime.UtcNow
        );
        (int Took, object? Answer, int StartsAt)[] calls =
        [
            (2, Outage, 0),
            (6, Outage, 5), // a quarter after the unanswered beat started, not after it ended
            (0, null, 11), // at once after a call that outlasted its quarter
            (0, Outage, 31), // an interval after the answered beat started
            (32, Outage, 36), // on the quarters counted from the last answered start, not from the loop's
            (0, Outage, 68), // at once after a call that outlasted the interval
            (30, null, 71), // back on those quarters, where the beat three intervals on is
            (1, catalogChanged, 101), // at once after an answered call that outlasted the interval
            (0, null, 121), // an interval after a beat that renewed and then failed to read the catalog
        ];

        var (starts, log) = await PaceAsync(timersLateBy: 0, [.. calls.Select(call => (call.Took, call.Answer))]);

        Assert.Equal(calls.Select(call => call.StartsAt), starts);
        Assert.Contains("heartbeat tick failed", Assert.Single(log.Errors).Message, StringComparison.Ordinal);
    }

    // A beat that woke early counts from the instant it was due, and one that woke late from when it started.
    [Theory]
    [InlineData(-1, new[] { 0, 4, 9, 29 })]
    [InlineData(6, new[] { 0, 11, 21, 47 })]
    public async Task A_pause_that_ends_early_or_late_brings_no_second_beat(int timersLateBy, int[] startsAt)
    {
        var (starts, _) = await PaceAsync(timersLateBy, (0, Outage), (0, Outage), (0, null), (0, null));

        Assert.Equal(startsAt, starts);
    }

    [Fact]
    public async Task A_store_that_fails_without_yielding_does_not_hold_the_caller_that_started_the_loop()
    {
        var clock = new ManualTimeProvider();
        using var cts = new CancellationTokenSource();
        using var returned = new ManualResetEventSlim();
        var (calls, heldCaller) = (0, false);
        var store = new ScriptedSession(_ =>
        {
            // Every call outlasts its pause, so no timer follows one. The second waits for the caller to hold the loop's task.
            clock.Advance(Interval);
            if (++calls == 2)
            {
                heldCaller = !returned.Wait(TimeSpan.FromSeconds(30));
                cts.Cancel();
            }

            throw Outage;
        });

        var running = OnClock(clock, store, new RecordingLogger()).RunAsync(cts.Token);
        returned.Set();
        await running.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.False(heldCaller);
    }

    /// <summary>
    /// Runs the loop against a store that takes each call's time on the test's clock and answers as scripted, and answers
    /// when each call started. Time counts in twentieths of the interval: a quarter is five.
    /// </summary>
    private static async Task<(List<int> Starts, RecordingLogger Log)> PaceAsync(
        int timersLateBy,
        params (int Took, object? Answer)[] calls
    )
    {
        var clock = new ManualTimeProvider();
        var origin = clock.GetUtcNow();
        using var cts = new CancellationTokenSource();
        var log = new RecordingLogger();
        List<int> starts = [];
        var store = new ScriptedSession(_ =>
        {
            starts.Add((int)((clock.GetUtcNow() - origin) / Unit));
            var (took, answer) = calls[starts.Count - 1];
            clock.Advance(Unit * took);
            if (starts.Count == calls.Length)
            {
                cts.Cancel();
            }

            return answer is Exception thrown ? throw thrown : answer;
        });

        // Each pause is ended as the loop arms it. The guard is for a loop that arms none and asks no more.
        var running = OnClock(new LateTimers(clock, Unit * timersLateBy), store, log).RunAsync(cts.Token);
        var guard = Stopwatch.StartNew();
        while (!running.IsCompleted)
        {
            Assert.True(guard.Elapsed < TimeSpan.FromSeconds(30), "the loop neither paused nor ended.");
            if (!clock.AdvanceToNextTimer())
            {
                await Task.Yield();
            }
        }

        await running;
        return (starts, log);
    }

    /// <summary>The test's clock with every timer firing <paramref name="late"/> after its time, or before it when negative, as a system timer can.</summary>
    private sealed class LateTimers(ManualTimeProvider clock, TimeSpan late) : TimeProvider
    {
        public override long TimestampFrequency => clock.TimestampFrequency;

        public override long GetTimestamp() => clock.GetTimestamp();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            clock.CreateTimer(callback, state, dueTime + late, period);
    }

    [Fact]
    public async Task A_stop_during_the_pause_ends_the_loop_without_an_error()
    {
        // The clock never moves, so only the stop can end the pause.
        var clock = new ManualTimeProvider();
        var log = new RecordingLogger();
        using var cts = new CancellationTokenSource();
        var running = OnClock(clock, new ScriptedSession(_ => null), log).RunAsync(cts.Token);

        await clock.FirstTimerArmed.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await cts.CancelAsync();
        await running.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.Empty(log.Errors);
    }

    private static WorkerHeartbeat OnClock(TimeProvider clock, ScriptedSession store, ILogger log)
    {
        // With a namespace, a renewal that answers a catalog stamp is followed by a catalog read, which no store answers.
        var context = HeartbeatContext();
        context.NamespaceId = 1;
        return new(
            store.Services().GetRequiredService<WorkersOperations>(),
            ScriptedSession.Unreachable.GetRequiredService<DefinitionsOperations>(),
            LoopOptions(),
            context,
            new InFlightJobRegistry(new JobsOptions()),
            recoveryPass: null!,
            log,
            time: clock
        );
    }

    private static WorkerContext HeartbeatContext()
    {
        var context = new WorkerContext(Registration);
        context.WorkerId = 1;
        return context;
    }

    // The lease extend renews no rows on every call but the scripted one.
    private static WorkersOperations ScriptedWorkerStore(
        CancellationTokenSource cts,
        int failOn,
        Exception? failure = null,
        bool cancellation = false
    ) => FailingOn(cts, failOn, failure, cancellation).Services().GetRequiredService<WorkersOperations>();

    // Answers the Nth call by cancelling the loop's own token and then failing, which is a connection
    // torn down under a running query at shutdown: the exact state in which a tick failure reaches
    // RunAsync's arms rather than being absorbed inside TickAsync. Every other call renews normally.
    private static ScriptedSession FailingOn(CancellationTokenSource cts, int failOn, Exception? failure, bool cancellation)
    {
        var calls = 0;
        return new ScriptedSession(_ =>
        {
            if (Interlocked.Increment(ref calls) != failOn)
            {
                return null;
            }

            cts.Cancel();
            throw cancellation ? new OperationCanceledException(cts.Token) : failure!;
        });
    }

    private sealed class RecordingLogger : ILogger
    {
        private readonly List<Entry> _entries = [];

        public IReadOnlyList<Entry> Errors
        {
            get
            {
                lock (_entries)
                {
                    return [.. _entries.Where(e => e.Level == LogLevel.Error)];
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
