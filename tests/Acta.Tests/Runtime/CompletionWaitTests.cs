using System.Collections.Concurrent;
using System.Diagnostics;
using Xunit;

namespace Acta.Tests.Runtime;

/// <summary>
/// The enqueue-and-wait loop against the in-process wakeup, no DB: a completion that commits while the
/// status read is in flight still wakes the waiter, a read that finds the job terminal leaves no
/// sleep behind, and fallback polls follow bounded jittered exponential backoff clamped to the budget.
/// </summary>
public sealed class CompletionWaitTests
{
    private const long JobId = 42;

    private static readonly TimeSpan Budget = TimeSpan.FromMinutes(2);

    /// <summary>
    /// A missed wake sleeps or falls back repeatedly, so a wait that ends in one wake finishes well under half the budget.
    /// </summary>
    private static readonly TimeSpan UnderBudget = Budget / 2;

    private sealed record Snapshot(bool Terminal);

    [Fact]
    public async Task A_completion_that_lands_during_the_read_wakes_the_waiter()
    {
        var wakeup = new RecordingWakeup();
        var reads = 0;

        // The first read sees the job running, and its completion commits and publishes before the read
        // returns; the second read sees it finished.
        async ValueTask<Snapshot?> Read(CancellationToken ct)
        {
            await Task.Yield();
            if (Interlocked.Increment(ref reads) == 1)
            {
                await wakeup.WakeAsync(WorkerWakeupChannel.JobCompletion(JobId), WorkerWakeupReason.JobFinished, ct);
                return new Snapshot(Terminal: false);
            }

            return new Snapshot(Terminal: true);
        }

        var started = Stopwatch.GetTimestamp();
        var (snapshot, timedOut) = await CompletionWait.AwaitAsync(
            wakeup,
            JobId,
            Read,
            static s => s.Terminal,
            Budget,
            TestContext.Current.CancellationToken
        );

        Assert.False(timedOut);
        Assert.True(snapshot!.Terminal);
        Assert.Equal(2, reads);
        Assert.Equal([WorkerWakeupWaitStatus.Signaled], wakeup.Results);
        Assert.True(Stopwatch.GetElapsedTime(started) < UnderBudget, "the wait fell through to its budget");
    }

    [Fact]
    public async Task A_terminal_first_read_returns_and_leaves_no_sleep_behind()
    {
        var wakeup = new InProcessWakeup();

        var (snapshot, timedOut) = await CompletionWait.AwaitAsync(
            wakeup,
            JobId,
            static _ => ValueTask.FromResult<Snapshot?>(new Snapshot(Terminal: true)),
            static s => s.Terminal,
            Budget,
            TestContext.Current.CancellationToken
        );

        Assert.False(timedOut);
        Assert.True(snapshot!.Terminal);

        // The abandoned sleep retired its waiter, so a later wait on the channel starts clean.
        Assert.Equal(
            WorkerWakeupWaitStatus.TimedOut,
            await wakeup.WaitAsync(WorkerWakeupChannel.JobCompletion(JobId), TimeSpan.FromMilliseconds(50), CancellationToken.None)
        );
    }

    [Fact]
    public async Task A_job_that_never_finishes_times_out_on_the_budget()
    {
        var (snapshot, timedOut) = await CompletionWait.AwaitAsync(
            new InProcessWakeup(),
            JobId,
            static _ => ValueTask.FromResult<Snapshot?>(new Snapshot(Terminal: false)),
            static s => s.Terminal,
            TimeSpan.FromMilliseconds(160),
            TestContext.Current.CancellationToken
        );

        Assert.True(timedOut);
        Assert.False(snapshot!.Terminal);
    }

    [Fact]
    public async Task A_read_that_finds_no_row_ends_the_wait_at_once()
    {
        var started = Stopwatch.GetTimestamp();

        var (snapshot, timedOut) = await CompletionWait.AwaitAsync(
            new InProcessWakeup(),
            JobId,
            static _ => ValueTask.FromResult<Snapshot?>(null),
            static s => s.Terminal,
            Budget,
            TestContext.Current.CancellationToken
        );

        Assert.False(timedOut);
        Assert.Null(snapshot);
        Assert.True(Stopwatch.GetElapsedTime(started) < UnderBudget, "a missing job spent the budget");
    }

    [Fact]
    public async Task Unwoken_polls_follow_bounded_jittered_backoff()
    {
        var wakeup = new ImmediateTimeoutWakeup();
        var reads = 0;

        var (snapshot, timedOut) = await CompletionWait.AwaitAsync(
            wakeup,
            JobId,
            _ => ValueTask.FromResult<Snapshot?>(new Snapshot(Terminal: ++reads == 6)),
            static s => s.Terminal,
            TimeSpan.FromSeconds(30),
            TestContext.Current.CancellationToken
        );

        Assert.False(timedOut);
        Assert.True(snapshot!.Terminal);
        Assert.Equal(6, wakeup.RequestedTimeouts.Count);
        Assert.InRange(wakeup.RequestedTimeouts[0].TotalMilliseconds, 45, 55);
        Assert.InRange(wakeup.RequestedTimeouts[1].TotalMilliseconds, 90, 110);
        Assert.InRange(wakeup.RequestedTimeouts[2].TotalMilliseconds, 225, 275);
        Assert.InRange(wakeup.RequestedTimeouts[3].TotalMilliseconds, 450, 550);
        Assert.InRange(wakeup.RequestedTimeouts[4].TotalMilliseconds, 900, 1100);
        Assert.InRange(wakeup.RequestedTimeouts[5].TotalMilliseconds, 900, 1100);
    }

    [Theory]
    [InlineData(0, 45, 55)]
    [InlineData(1, 90, 110)]
    [InlineData(2, 225, 275)]
    [InlineData(3, 450, 550)]
    [InlineData(4, 900, 1100)]
    [InlineData(12, 900, 1100)]
    public void NextPollDelay_steps_through_bounded_jittered_schedule(int attempt, int minMs, int maxMs)
    {
        for (var i = 0; i < 32; i++)
        {
            var delay = CompletionWait.NextPollDelay(attempt, TimeSpan.FromMinutes(1));
            Assert.InRange(delay.TotalMilliseconds, minMs, maxMs);
        }
    }

    [Fact]
    public void NextPollDelay_clamps_to_remaining_budget()
    {
        var remaining = TimeSpan.FromMilliseconds(12);

        for (var attempt = 0; attempt <= 6; attempt++)
        {
            Assert.Equal(remaining, CompletionWait.NextPollDelay(attempt, remaining));
        }
    }

    /// <summary>
    /// The in-process wakeup, recording how each sleep ended. A sleep here ends by its wake or by the guard, never by the
    /// loop's poll delay: whether a wake lands inside that delay is the machine's speed, and a wake that found no waiter
    /// leaves the sleep to the guard.
    /// </summary>
    private sealed class RecordingWakeup : IWorkerWakeup
    {
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

        private readonly InProcessWakeup _inner = new();

        public ConcurrentQueue<WorkerWakeupWaitStatus> Results { get; } = [];

        public ValueTask WakeAsync(WorkerWakeupChannel channel, WorkerWakeupReason reason, CancellationToken ct = default) =>
            _inner.WakeAsync(channel, reason, ct);

        public async ValueTask<WorkerWakeupWaitStatus> WaitAsync(WorkerWakeupChannel channel, TimeSpan timeout, CancellationToken ct)
        {
            var status = await _inner.WaitAsync(channel, Guard, ct);
            Results.Enqueue(status);
            return status;
        }
    }

    private sealed class ImmediateTimeoutWakeup : IWorkerWakeup
    {
        public List<TimeSpan> RequestedTimeouts { get; } = [];

        public ValueTask WakeAsync(WorkerWakeupChannel channel, WorkerWakeupReason reason, CancellationToken ct = default) =>
            ValueTask.CompletedTask;

        public ValueTask<WorkerWakeupWaitStatus> WaitAsync(WorkerWakeupChannel channel, TimeSpan timeout, CancellationToken ct)
        {
            RequestedTimeouts.Add(timeout);
            return ValueTask.FromResult(WorkerWakeupWaitStatus.TimedOut);
        }
    }
}
