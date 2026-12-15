using Xunit;

namespace Acta.Tests.Context;

/// <summary>
/// Overload resolution of <c>RunWithLockAsync</c>'s action, with and without the lock it is handed: a lambda that returns a
/// value picks the result overload, and an <c>async</c> lambda with no value picks the one without.
/// </summary>
public sealed class RunWithLockAsyncOverloadTests
{
    [Fact]
    public async Task A_lambda_returning_a_task_of_a_value_picks_the_result_overload()
    {
        var ctx = new RecordingJobContext();

        int result = await ctx.RunWithLockAsync("key", () => Task.FromResult(42));

        Assert.Equal(42, result);
    }

    [Fact]
    public async Task An_async_lambda_returning_a_value_picks_the_result_overload()
    {
        var ctx = new RecordingJobContext();

        int result = await ctx.RunWithLockAsync("key", async () =>
        {
            await Task.Yield();
            return 7;
        });

        Assert.Equal(7, result);
    }

    [Fact]
    public async Task An_async_lambda_with_no_value_picks_the_overload_without_a_result()
    {
        var ctx = new RecordingJobContext();
        var runs = 0;

        await ctx.RunWithLockAsync("key", async () =>
        {
            await Task.Yield();
            runs++;
        });

        Assert.Equal(1, runs);
        Assert.Equal(1, ctx.LockReleaseCalls);
    }

    [Fact]
    public async Task An_action_that_takes_the_lock_is_handed_the_hold_it_runs_under()
    {
        var ctx = new RecordingJobContext();
        var written = new List<long>();

        await ctx.RunWithLockAsync("key", async held =>
        {
            await Task.Yield();
            written.Add(held.FencingToken);
        });
        long returned = await ctx.RunWithLockAsync("key", held => Task.FromResult(held.FencingToken));

        Assert.Equal([1L], written);
        Assert.Equal(2L, returned);
        Assert.Equal(2, ctx.LockReleaseCalls);
    }
}
