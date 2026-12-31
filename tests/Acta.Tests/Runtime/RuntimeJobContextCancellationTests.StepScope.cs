using Xunit;

namespace Acta.Tests.Runtime;

public sealed partial class RuntimeJobContextCancellationTests
{
    [Fact]
    public async Task A_nested_step_cannot_send_an_enqueue_on_its_parents_step()
    {
        var db = StepSession();
        var ctx = Context(db, CancellationToken.None);
        await ctx.RunStepAsync("outer", outer => ctx.RunStepAsync("inner", async inner =>
            {
                await Assert.ThrowsAsync<NotSupportedException>(() => inner.GetDbConnectionAsync());
                await Assert.ThrowsAsync<InvalidOperationException>(() => outer.EnqueueAsync(7));
            }));
        Assert.Equal(["RecordJobStep", "RecordJobStep"], db.Calls.Select(call => call.Stem));
    }

    [Fact]
    public async Task A_failed_ask_closes_its_own_flow_and_leaves_a_parallel_step_alone()
    {
        var db = StepSession();
        var ctx = Context(db, CancellationToken.None);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var guarded = ctx.RunStepAsync("guarded", async step =>
        {
            await Assert.ThrowsAsync<NotSupportedException>(() => step.GetDbConnectionAsync());
            started.SetResult();
            await release.Task;
            await Assert.ThrowsAsync<InvalidOperationException>(() => ctx.NoteAsync("inside"));
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        try
        {
            await ctx.RunStepAsync("other", () => ctx.RunStepAsync("nested", () => Task.CompletedTask));
        }
        finally
        {
            release.SetResult();
        }
        await guarded;
        Assert.Equal(["RecordJobStep", "RecordJobStep", "RecordJobStep"], db.Calls.Select(call => call.Stem));
    }
}
