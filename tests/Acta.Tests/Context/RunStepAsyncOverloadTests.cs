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

        Assert.Equal(StepOptions.Inherit, Assert.Single(ctx.Steps).Options);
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
}
