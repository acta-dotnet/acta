using Xunit;

namespace Acta.Tests.Context;

/// <summary>
/// WaitChildrenAsync, the group wait: waits for every child, returns outcomes in caller order, never throws on a failed child,
/// refuses a bad argument before it waits on any child, and ThrowIfAnyFailed is the opt-in escalation.
/// </summary>
public sealed class WaitChildrenAsyncTests
{
    private readonly record struct Probe;

    [Fact]
    public async Task Join_waits_all_children_and_preserves_caller_order()
    {
        var ctx = new RecordingJobContext();
        var a = await ctx.EnqueueChildAsync("reserve-inventory", new Probe());
        var b = await ctx.EnqueueChildAsync("charge-card", new Probe());
        var c = await ctx.EnqueueChildAsync("fraud-check", new Probe());

        var joined = await ctx.WaitChildrenAsync([c, a, b]);

        Assert.Equal([c.JobRef, a.JobRef, b.JobRef], joined.Children.Select(o => o.JobRef));
        Assert.Equal(3, ctx.Events.Count(e => e.StartsWith("wait:")));
        Assert.True(joined.Succeeded);
    }

    [Fact]
    public async Task Join_returns_failed_outcomes_without_throwing()
    {
        var ctx = new RecordingJobContext(new Dictionary<string, JobStatus> { ["charge-card"] = JobStatus.Failed });
        var a = await ctx.EnqueueChildAsync("reserve-inventory", new Probe());
        var b = await ctx.EnqueueChildAsync("charge-card", new Probe());

        var joined = await ctx.WaitChildrenAsync([a, b]);

        Assert.False(joined.Succeeded);
        var failed = Assert.Single(joined.Failed);
        Assert.Equal(b.JobId, failed.JobId);
        Assert.Equal(JobStatus.Failed, failed.Status);
    }

    [Fact]
    public async Task ThrowIfAnyFailed_throws_with_failed_outcomes()
    {
        var ctx = new RecordingJobContext(new Dictionary<string, JobStatus> { ["charge-card"] = JobStatus.Cancelled });
        var a = await ctx.EnqueueChildAsync("reserve-inventory", new Probe());
        var b = await ctx.EnqueueChildAsync("charge-card", new Probe());

        var joined = await ctx.WaitChildrenAsync([a, b]);

        var ex = Assert.Throws<ChildGroupException>(joined.ThrowIfAnyFailed);
        Assert.Equal(b.JobId, Assert.Single(ex.Failed).JobId);
        // The message names each child by its ref, never by its numeric id.
        Assert.Contains($"{b.JobRef}:Cancelled", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThrowIfAnyFailed_is_silent_when_all_succeed()
    {
        var ctx = new RecordingJobContext();
        var a = await ctx.EnqueueChildAsync("reserve-inventory", new Probe());
        var b = await ctx.EnqueueChildAsync("charge-card", new Probe());

        var joined = await ctx.WaitChildrenAsync([a, b]);

        joined.ThrowIfAnyFailed();
        Assert.True(joined.Succeeded);
    }

    [Fact]
    public async Task Join_validates_every_argument_before_any_store_call()
    {
        var ctx = new RecordingJobContext();
        var child = await ctx.EnqueueChildAsync("only", new Probe());
        // An id of 0 is a handle read back from a step's record, which the wait reads by its ref.
        var unstarted = new EnqueueJobResponse(-1, JobRef.New(), EnqueueJobAction.Inserted);
        Func<IReadOnlyList<EnqueueJobResponse>, Task>[] joins =
        [
            children => ctx.WaitChildrenAsync(children),
            children => ctx.WaitChildrenAsync(children, TimeSpan.FromMinutes(5)),
        ];

        foreach (var join in joins)
        {
            await Assert.ThrowsAsync<ArgumentNullException>(() => join(null!));
            await Assert.ThrowsAsync<ArgumentNullException>(() => join([child, null!]));
            var badId = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => join([child, unstarted]));
            Assert.Equal("children", badId.ParamName);
        }
        var badTimeout = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ctx.WaitChildrenAsync([child], TimeSpan.MaxValue));

        // A bad child anywhere in the list stops either join before it arms a latch or stores a deadline, so a rejected
        // group never leaves a half-armed wait behind.
        Assert.Equal("timeout", badTimeout.ParamName);
        Assert.Equal(["start:only"], ctx.Events);
    }
}
