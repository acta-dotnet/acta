using Xunit;

namespace Acta.Tests.Context;

/// <summary>
/// Overload resolution of <c>GetOrSetVariableAsync</c>'s two parameterless factories: a factory that returns a task
/// stores the task's value, never the task, and a synchronous factory stores its value through the same path.
/// </summary>
public sealed class GetOrSetVariableAsyncOverloadTests
{
    [Fact]
    public async Task A_factory_returning_a_task_stores_its_value()
    {
        var ctx = new RecordingJobContext();

        int stored = await ctx.GetOrSetVariableAsync("seed", () => Task.FromResult(5));

        Assert.Equal(5, stored);
        Assert.Equal(5, await ctx.GetVariableAsync<int>("seed"));
    }

    [Fact]
    public async Task An_async_factory_stores_its_value()
    {
        var ctx = new RecordingJobContext();

        int stored = await ctx.GetOrSetVariableAsync("seed", async () =>
        {
            await Task.Yield();
            return 5;
        });

        Assert.Equal(5, stored);
        Assert.Equal(5, await ctx.GetVariableAsync<int>("seed"));
    }

    [Fact]
    public async Task A_synchronous_factory_stores_its_value_once()
    {
        var ctx = new RecordingJobContext();
        var calls = 0;

        int first = await ctx.GetOrSetVariableAsync("seed", () => ++calls * 5);
        int second = await ctx.GetOrSetVariableAsync("seed", () => ++calls * 5);

        Assert.Equal(5, first);
        Assert.Equal(5, second);
        Assert.Equal(1, calls);
        Assert.Equal(5, await ctx.GetVariableAsync<int>("seed"));
    }
}
