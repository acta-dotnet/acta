using TestJobs;
using Xunit;

namespace Acta.Tests.Context;

/// <summary>
/// The first ask closes the job context even when a helper makes it and opening fails.
/// </summary>
public sealed class StepClosedContextTests
{
    [Fact]
    public async Task Every_job_operation_is_refused_before_anything_else_after_a_failed_ask()
    {
        var ctx = new RecordingJobContext();
        Assert.NotEmpty(StepTransactionProbes.JobOperations);

        await ctx.RunStepAsync(StepTransactionProbes.Step, async step =>
        {
            await Assert.ThrowsAsync<NotSupportedException>(() => step.GetDbTransactionAsync());
            Assert.Empty(await StepTransactionProbes.CheckCallsAsync(ctx));
        });

        Assert.Empty(ctx.Events);
    }

    [Fact]
    public async Task The_body_can_write_and_run_a_nested_step_until_a_helper_asks_for_the_database()
    {
        var ctx = new RecordingJobContext();

        await ctx.RunStepAsync("save", async step =>
        {
            await ctx.SetVariableAsync("before", 7);
            await ctx.RunStepAsync("inside", _ => Task.CompletedTask);
            await AskAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => ctx.SetVariableAsync("after", 7));

            async Task AskAsync() => await Assert.ThrowsAsync<NotSupportedException>(() => step.GetDbConnectionAsync());
        });

        Assert.Equal(7, await ctx.GetVariableAsync<int>("before"));
        Assert.False(await ctx.ExistsVariableAsync("after"));
    }

    [Fact]
    public async Task The_refusal_ends_with_the_body()
    {
        var ctx = new RecordingJobContext();

        await ctx.RunStepAsync("save", step => Assert.ThrowsAsync<NotSupportedException>(() => step.GetDbTransactionAsync()));
        await ctx.SetVariableAsync("after", 7);

        Assert.Equal(7, await ctx.GetVariableAsync<int>("after"));
    }
}
