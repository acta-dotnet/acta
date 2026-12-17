using Acta;

namespace TestJobs;

/// <summary>Which job a parameterized try-wait parent probe should start as its one child.</summary>
public sealed record TryWaitChildStart(string ChildJobName);

/// <summary>The id and ref of a job the probe did not start itself, and whether its wait on that job has a bound.</summary>
public sealed record TryWaitForeignStart(long ForeignJobId, JobRef ForeignJobRef, bool Bounded = true);

/// <summary>What a parent handler observed after its bounded child wait resolved.</summary>
public sealed record ChildWaitReport(bool TimedOut, bool Completed, long ChildJobId, ChildOutcomeEntry? Outcome);

/// <summary>
/// Bounded child-wait probes. Every wait is armed far enough out that only a deliberate rewind of the
/// stored expiration can expire it, so a timing flake cannot masquerade as a timeout. Each parent
/// writes a note after the wait, which appends rather than upserts and so counts resumptions exactly.
/// </summary>
public static class ChildTimeoutProbes
{
    private static readonly TimeSpan LongWait = TimeSpan.FromMinutes(30);

    /// <summary>A child that succeeds on its first tick and needs no input.</summary>
    [Job("job-child-quick")]
    public static Task ChildQuick(JobContext ctx, CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// A child that leaves a live grandchild behind it and then parks, so a parent timing out on it has
    /// a real subtree to cancel.
    /// </summary>
    [Job("job-child-with-grandchild")]
    public static async Task ChildWithGrandchild(JobContext ctx, CancellationToken ct)
    {
        await ctx.EnqueueChildAsync("grand", ctx.JobNamespace, "job-wait-signal", JobPayload.None);
        await ctx.WaitSignalAsync("go");
    }

    [Job("job-parent-try-wait-child")]
    public static async Task<ChildWaitReport> ParentTryWaitChild(TryWaitChildStart input, JobContext ctx, CancellationToken ct)
    {
        var child = await ctx.EnqueueChildAsync("only", ctx.JobNamespace, input.ChildJobName, JobPayload.None);
        var result = await ctx.WaitChildAsync(child, LongWait);
        await ctx.NoteAsync("child wait resumed");
        await ctx.SetVariableAsync("ran.after", true);
        return Report(result);
    }

    /// <summary>
    /// Waits on one child that owns a subtree while a sibling child runs beside it, so the cascade's
    /// reach can be pinned in both directions: down through the awaited child, never sideways.
    /// </summary>
    [Job("job-parent-try-wait-child-subtree")]
    public static async Task<ChildWaitReport> ParentTryWaitChildSubtree(JobContext ctx, CancellationToken ct)
    {
        var slow = await ctx.EnqueueChildAsync("slow", ctx.JobNamespace, "job-child-with-grandchild", JobPayload.None);
        await ctx.EnqueueChildAsync("sibling", ctx.JobNamespace, "job-wait-signal", JobPayload.None);
        var result = await ctx.WaitChildAsync(slow, LongWait);
        await ctx.NoteAsync("child wait resumed");
        await ctx.SetVariableAsync("ran.after", true);
        return Report(result);
    }

    /// <summary>
    /// Times out on a bounded child wait, parks, and on the replay after that waits on the SAME child
    /// with the unbounded overload. Stands in for code redeployed without the bound over a job whose
    /// latch is already Expired: a child wait answers an outcome either way, so the unbounded overload
    /// resolves TimedOut too and the parent runs on.
    /// </summary>
    [Job("job-parent-try-wait-child-then-unbounded")]
    public static async Task ParentTryWaitChildThenUnbounded(JobContext ctx, CancellationToken ct)
    {
        var child = await ctx.EnqueueChildAsync("only", ctx.JobNamespace, "job-wait-signal", JobPayload.None);
        if (await ctx.ExistsVariableAsync("child.timed-out"))
        {
            _ = await ctx.WaitChildAsync(child);
            await ctx.NoteAsync("unbounded child wait resumed");
            return;
        }

        var result = await ctx.WaitChildAsync(child, LongWait);
        await ctx.SetVariableAsync("child.timed-out", result.TimedOut);
        await ctx.WaitSignalAsync("hold");
    }

    /// <summary>
    /// Waits on the job its input names: its own child when a spec enqueued that job under it, and otherwise a job
    /// that is not its child at all, the shape a caller bug takes.
    /// </summary>
    [Job("job-parent-try-wait-foreign-job")]
    public static async Task<ChildWaitReport> ParentTryWaitForeignJob(TryWaitForeignStart input, JobContext ctx, CancellationToken ct)
    {
        var foreign = new EnqueueJobResponse(input.ForeignJobId, input.ForeignJobRef, EnqueueJobAction.Deduplicated);
        if (!input.Bounded)
        {
            (await ctx.WaitChildAsync(foreign)).ThrowIfFailed();
        }

        var result = await ctx.WaitChildAsync(foreign, LongWait);
        await ctx.NoteAsync("foreign wait resumed");
        return Report(result);
    }

    /// <summary>
    /// The compensation shape: a parent that outlives its timed-out child, starts a replacement and
    /// joins on that one instead. Replaying it re-enters the expired wait before it re-dedupes the
    /// replacement, which is what makes the cancel's idempotence observable.
    /// </summary>
    [Job("job-parent-try-wait-child-then-retry")]
    public static async Task<ChildWaitReport> ParentTryWaitChildThenRetry(JobContext ctx, CancellationToken ct)
    {
        var first = await ctx.EnqueueChildAsync("first", ctx.JobNamespace, "job-wait-signal", JobPayload.None);
        var result = await ctx.WaitChildAsync(first, LongWait);
        if (!result.TimedOut)
        {
            return Report(result);
        }

        var replacement = await ctx.EnqueueChildAsync("second", ctx.JobNamespace, "job-child-quick", JobPayload.None);
        var landed = await ctx.WaitChildAsync(replacement);
        await ctx.NoteAsync("replacement child joined");
        return new ChildWaitReport(TimedOut: true, Completed: false, result.JobId, ChildOutcomeEntry.Of(landed));
    }

    // A timed-out wait reports no outcome: the status it carries is the one Acta drove the child to.
    private static ChildWaitReport Report(JobOutcome result) =>
        new(result.TimedOut, !result.TimedOut, result.JobId, result.TimedOut ? null : ChildOutcomeEntry.Of(result));
}
