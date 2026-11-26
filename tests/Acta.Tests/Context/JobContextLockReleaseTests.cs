using Xunit;

namespace Acta.Tests.Context;

public sealed class JobContextLockReleaseTests
{
    [Fact]
    public async Task Release_failure_does_not_replace_successful_action_result()
    {
        var releaseFailure = new TimeoutException("release failed");
        var ctx = new RecordingJobContext { LockReleaseException = releaseFailure };

        var result = await ctx.RunWithLockAsync("key", () => Task.FromResult(42));

        Assert.Equal(42, result);
        Assert.Equal(1, ctx.LockReleaseCalls);
        Assert.Same(releaseFailure, Assert.Single(ctx.LockReleaseFailures));
    }

    [Fact]
    public async Task An_action_ended_by_the_attempt_or_a_token_of_its_own_still_releases_the_lock()
    {
        // The action takes no token: it observes the handler's, which is the attempt's, or one of its own.
        using var attempt = new CancellationTokenSource();
        var byAttempt = new RecordingJobContext { Attempt = attempt };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => byAttempt.RunWithLockAsync("key", async () =>
            {
                await attempt.CancelAsync();
                byAttempt.CancellationToken.ThrowIfCancellationRequested();
            }));
        Assert.Equal(1, byAttempt.LockReleaseCalls);
        Assert.False(byAttempt.LockReleaseCancellable);

        using var own = new CancellationTokenSource();
        var byOwn = new RecordingJobContext();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => byOwn.RunWithLockAsync("key", async () =>
            {
                await own.CancelAsync();
                own.Token.ThrowIfCancellationRequested();
            }));
        Assert.Equal(1, byOwn.LockReleaseCalls);
    }

    [Fact]
    public async Task Release_failure_does_not_mask_action_failure()
    {
        var actionFailure = new InvalidOperationException("handler failed");
        var ctx = new RecordingJobContext { LockReleaseException = new TimeoutException("release failed") };

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ctx.RunWithLockAsync<int>("key", () => Task.FromException<int>(actionFailure))
        );

        Assert.Same(actionFailure, thrown);
        Assert.Equal(1, ctx.LockReleaseCalls);
        Assert.Single(ctx.LockReleaseFailures);
    }

    [Fact]
    public async Task A_hold_answered_too_late_runs_no_action_and_is_released()
    {
        // The acquire's answer arrived past the hold's runway, so tracking it stopped the attempt: another holder may
        // already have the key, and the action must not run under it.
        using var attempt = new CancellationTokenSource();
        var ctx = new RecordingJobContext { Attempt = attempt, AcquireStopsAttempt = true };
        var ran = false;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ctx.RunWithLockAsync("key", () =>
            {
                ran = true;
                return Task.CompletedTask;
            }));

        Assert.False(ran);
        Assert.Equal(1, ctx.LockReleaseCalls);
    }

    [Fact]
    public async Task Release_failure_does_not_mask_action_cancellation()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var ctx = new RecordingJobContext { LockReleaseException = new TimeoutException("release failed") };

        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ctx.RunWithLockAsync<int>("key", () => Task.FromCanceled<int>(cts.Token))
        );

        Assert.Equal(cts.Token, thrown.CancellationToken);
        Assert.Equal(1, ctx.LockReleaseCalls);
        Assert.Single(ctx.LockReleaseFailures);
    }
}
