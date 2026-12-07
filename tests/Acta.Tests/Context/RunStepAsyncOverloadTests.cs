using Xunit;

namespace Acta.Tests.Context;

/// <summary>
/// Overload resolution of <c>RunStepAsync</c>'s body: a lambda with no value picks the overload without a result, and a
/// lambda that returns a value picks the result overload, with no ambiguity between them.
/// </summary>
public sealed class RunStepAsyncOverloadTests
{
    [Fact]
    public async Task Void_overload_resolves_for_a_lambda_literal_without_ambiguity()
    {
        var ctx = new RecordingJobContext();
        var ct = TestContext.Current.CancellationToken;

        await ctx.RunStepAsync("ship", async step =>
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
        });

        Assert.False(Assert.Single(ctx.Steps).AtMostOnce);
    }

    [Fact]
    public async Task Result_overload_resolves_for_a_value_returning_lambda_literal_without_ambiguity()
    {
        var ctx = new RecordingJobContext();
        var ct = TestContext.Current.CancellationToken;

        int result = await ctx.RunStepAsync("reserve-stock", async step =>
        {
            await Task.Yield();
            return ct.IsCancellationRequested ? -1 : 7;
        });

        Assert.Equal(7, result);
    }

    [Fact]
    public async Task Parameterless_void_overload_runs_and_forwards_atMostOnce()
    {
        var ctx = new RecordingJobContext();
        var ran = false;

        await ctx.RunStepAsync(
            "send-receipt",
            async () =>
            {
                await Task.Yield();
                ran = true;
            },
            atMostOnce: true
        );

        Assert.True(ran);
        var step = Assert.Single(ctx.Steps);
        Assert.Equal("send-receipt", step.Name);
        Assert.True(step.AtMostOnce);
    }

    [Fact]
    public async Task Parameterless_result_overload_returns_value_and_validates_body()
    {
        var ctx = new RecordingJobContext();

        int result = await ctx.RunStepAsync("compute-total", async () =>
        {
            await Task.Yield();
            return 42;
        });

        Assert.Equal(42, result);
        await Assert.ThrowsAsync<ArgumentNullException>(() => ctx.RunStepAsync("empty", (Func<Task>)null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => ctx.RunStepAsync("empty", (Func<Task<int>>)null!));
    }
}
