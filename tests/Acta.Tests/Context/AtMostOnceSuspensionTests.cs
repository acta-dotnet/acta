using Xunit;

namespace Acta.Tests.Context;

/// <summary>
/// Every call that can suspend the job is refused inside an at-most-once step body, at the call and before it writes
/// anything: the resume would replay the body. Outside one, the same calls run.
/// </summary>
public sealed class AtMostOnceSuspensionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(1);

    private static readonly EnqueueJobResponse Child = new(7, JobRef.New(), EnqueueJobAction.Inserted);

    public static TheoryData<string> Calls => [.. SuspendingCalls.Keys];

    private static readonly Dictionary<string, Func<JobContext, Task>> SuspendingCalls = new()
    {
        ["SleepAsync"] = ctx => ctx.SleepAsync("nap", TimeSpan.FromMinutes(1)),
        ["SleepUntilAsync"] = ctx => ctx.SleepUntilAsync("nap", DateTimeOffset.UtcNow.AddMinutes(1)),
        ["WaitSignalAsync"] = ctx => ctx.WaitSignalAsync("approval"),
        ["WaitSignalAsync<T>"] = ctx => ctx.WaitSignalAsync<string>("approval"),
        ["WaitSignalAsync timeout"] = ctx => ctx.WaitSignalAsync("approval", Timeout),
        ["WaitSignalAsync<T> timeout"] = ctx => ctx.WaitSignalAsync<string>("approval", Timeout),
        ["WaitChildAsync"] = ctx => ctx.WaitChildAsync(Child),
        ["WaitChildAsync timeout"] = ctx => ctx.WaitChildAsync(Child, Timeout),
        ["CallChildAsync"] = ctx => ctx.CallChildAsync("ship", new NoInput()),
        ["CallChildAsync timeout"] = ctx => ctx.CallChildAsync("ship", new NoInput(), Timeout),
        ["WaitChildrenAsync"] = ctx => ctx.WaitChildrenAsync([]),
        ["WaitChildrenAsync timeout"] = ctx => ctx.WaitChildrenAsync([], Timeout),
        ["MapAsync"] = ctx => ctx.MapAsync("ship", new[] { 1 }, i => i, _ => new NoInput()),
        ["MapAsync timeout"] = ctx => ctx.MapAsync("ship", new[] { 1 }, i => i, _ => new NoInput(), Timeout),
        ["RescheduleAsync"] = ctx => ctx.RescheduleAsync(TimeSpan.FromMinutes(1)),
        ["RescheduleUntilAsync"] = ctx => ctx.RescheduleUntilAsync(DateTimeOffset.UtcNow.AddMinutes(1)),
        ["PauseAsync"] = ctx => ctx.PauseAsync(),
    };

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task A_suspending_call_inside_an_at_most_once_body_is_refused_before_it_writes(string call)
    {
        var ctx = new RecordingJobContext();

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ctx.RunStepAsync("charge", step => SuspendingCalls[call](ctx), atMostOnce: true)
        );

        Assert.Contains("AtMostOnce step 'charge'", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Move the wait out of the step.", refused.Message, StringComparison.Ordinal);
        Assert.Empty(ctx.Events);
    }

    [Fact]
    public async Task A_nested_ordinary_step_inherits_the_refusal_and_the_mark_ends_with_the_at_most_once_step()
    {
        var ctx = new RecordingJobContext();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ctx.RunStepAsync("charge", step => ctx.RunStepAsync("inner", step => ctx.WaitSignalAsync("approval")), atMostOnce: true)
        );
        await ctx.RunStepAsync("charge-again", step => Task.CompletedTask, atMostOnce: true);

        // Outside an at-most-once body the same waits run: after one, and inside an ordinary step.
        await ctx.WaitSignalAsync("approval");
        await ctx.RunStepAsync("approve", step => ctx.WaitSignalAsync("approval"));
        Assert.Equal(["wait:approval", "wait:approval"], ctx.Events);
    }
}
