using Xunit;

namespace Acta.Tests.Context;

/// <summary>
/// Every call that can suspend the job is refused inside an at-most-once or check step body, at the call and before it
/// writes anything: the resume would replay the body, or ask the check and skip the rest of it. Outside one, the same
/// calls run.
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
            ctx.RunStepAsync("charge", step => SuspendingCalls[call](ctx), o => o.AtMostOnce())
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
            ctx.RunStepAsync("charge", step => ctx.RunStepAsync("inner", step => ctx.WaitSignalAsync("approval")), o => o.AtMostOnce())
        );
        await ctx.RunStepAsync("charge-again", step => Task.CompletedTask, o => o.AtMostOnce());

        // Outside an at-most-once body the same waits run: after one, and inside an ordinary step.
        await ctx.WaitSignalAsync("approval");
        await ctx.RunStepAsync("approve", step => ctx.WaitSignalAsync("approval"));
        Assert.Equal(["wait:approval", "wait:approval"], ctx.Events);
    }

    public static TheoryData<string, string> CallsInEachCheckForm
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var call in SuspendingCalls.Keys)
            {
                foreach (var form in CheckForms.Keys)
                {
                    data.Add(call, form);
                }
            }
            return data;
        }
    }

    // The three forms of RunStepWithCheckAsync around the same body, with a check that finds nothing.
    private static readonly Dictionary<string, Func<JobContext, Func<StepContext, Task>, Task>> CheckForms = new()
    {
        ["reference"] = (ctx, body) =>
            ctx.RunStepWithCheckAsync(
                "charge",
                async step =>
                {
                    await body(step);
                    return "ch_1";
                },
                step => Task.FromResult<string?>(null)
            ),
        ["value"] = (ctx, body) =>
            ctx.RunStepWithCheckAsync(
                "charge",
                async step =>
                {
                    await body(step);
                    return 1;
                },
                step => Task.FromResult<int?>(null)
            ),
        ["no result"] = (ctx, body) => ctx.RunStepWithCheckAsync("charge", body, step => Task.FromResult(false)),
    };

    // The refusal is a StepFailedException, which no retry runs again: a retry would ask the check, find the body's
    // effect, and skip the rest of the body.
    [Theory]
    [MemberData(nameof(CallsInEachCheckForm))]
    public async Task A_suspending_call_inside_a_check_step_body_fails_the_step_for_good_before_it_writes(string call, string form)
    {
        var ctx = new RecordingJobContext();

        var refused = await Assert.ThrowsAsync<StepFailedException>(() => CheckForms[form](ctx, step => SuspendingCalls[call](ctx)));

        Assert.Equal("charge", refused.StepName);
        Assert.Contains("inside a check step's body is refused", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Move the wait between steps.", refused.Message, StringComparison.Ordinal);
        Assert.Empty(ctx.Events);
    }

    [Fact]
    public async Task The_mark_ends_with_the_check_step()
    {
        var ctx = new RecordingJobContext();

        Assert.Equal(
            "ch_1",
            await ctx.RunStepWithCheckAsync("charge", step => Task.FromResult("ch_1"), step => Task.FromResult<string?>(null))
        );
        Assert.Equal(3, await ctx.RunStepWithCheckAsync("count", step => Task.FromResult(3), step => Task.FromResult<int?>(null)));
        await ctx.RunStepWithCheckAsync("refund", step => Task.CompletedTask, step => Task.FromResult(false));

        // A wait after a check step runs, and so does one inside an ordinary step.
        await ctx.WaitSignalAsync("approval");
        await ctx.RunStepAsync("approve", step => ctx.WaitSignalAsync("approval"));
        Assert.Equal(["wait:approval", "wait:approval"], ctx.Events);
        Assert.Equal([true, true, true, false], ctx.Steps.Select(step => step.Checked));
    }
}
