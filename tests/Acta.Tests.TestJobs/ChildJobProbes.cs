using System.Collections.Concurrent;
using Acta;

namespace TestJobs;

/// <summary>Input for the child-echo probe; the child returns it doubled.</summary>
public sealed record ChildEcho(int Value);

/// <summary>Result of the child-echo probe.</summary>
public sealed record ChildEchoResult(int Doubled);

/// <summary>Input for the cross-namespace parent probe: where to start the child.</summary>
public sealed record CrossNamespaceStart(string ChildNamespace);

/// <summary>
/// One awaited child's outcome, flattened to plain fields so it survives the JSON round trip through the result store;
/// the computed flags are read inside the handler, where the framework type still carries them.
/// </summary>
public sealed record ChildOutcomeEntry(long ChildJobId, JobStatus Status, bool TimedOut, bool Succeeded, string? FailureMessage = null)
{
    public static ChildOutcomeEntry Of(JobOutcome outcome) =>
        new(outcome.JobId, outcome.Status, outcome.TimedOut, outcome.Succeeded, outcome.FailureMessage);
}

/// <summary>
/// Child-job probe handlers. Parents start named children and join on their outcome latches;
/// handlers restart from the top on every attempt, so each step is replay-safe by construction.
/// </summary>
public static class ChildJobProbes
{
    /// <summary>How many child inputs each counted map built, by its parent's job id.</summary>
    public static readonly ConcurrentDictionary<long, int> MapInputsBuilt = new();

    [Job("job-child-echo")]
    public static Task<ChildEchoResult> ChildEcho(ChildEcho input, CancellationToken ct) =>
        Task.FromResult(new ChildEchoResult(input.Value * 2));

    [Job("job-child-fail")]
    public static Task ChildFail(JobContext ctx, CancellationToken ct) => ctx.FailAsync("child says no \"thanks\" äß");

    [Job("job-parent-one")]
    public static async Task<ChildEchoResult> ParentOne(JobContext ctx, CancellationToken ct)
    {
        var outcome = await ctx.CallChildAsync("echo", TestJobsManifest.JobChildEcho(new ChildEcho(21)));
        return outcome.ValueOrThrow();
    }

    /// <summary>Maps three generated calls of a job with a result under options every child gets, and sums their results.</summary>
    [Job("job-parent-map-typed")]
    public static async Task<ChildEchoResult> ParentMapTyped(JobContext ctx, CancellationToken ct)
    {
        var echoes = await ctx.MapAsync(
            "echo",
            (int[])[1, 2, 3],
            n => n,
            n => TestJobsManifest.JobChildEcho(new ChildEcho(n)),
            o => o.Priority(JobPriority.High)
        );
        return new ChildEchoResult(echoes.Items.Sum(item => item.Outcome.ValueOrThrow().Doubled));
    }

    /// <summary>Maps three children and counts the inputs it builds, which a child answered from its row does not need.</summary>
    [Job("job-parent-map-counted")]
    public static async Task<ChildEchoResult> ParentMapCounted(JobContext ctx, CancellationToken ct)
    {
        var echoes = await ctx.MapAsync(
            "echo",
            (int[])[1, 2, 3],
            n => n,
            n =>
            {
                MapInputsBuilt.AddOrUpdate(ctx.JobId, 1, static (_, built) => built + 1);
                return new ChildEcho(n);
            }
        );
        return new ChildEchoResult(echoes.Items.Count(item => item.Outcome.Succeeded));
    }

    /// <summary>Calls its child through the manifest's generated call, which names the child's job and its result type.</summary>
    [Job("job-parent-by-call")]
    public static async Task<ChildEchoResult> ParentByCall(JobContext ctx, CancellationToken ct) =>
        (await ctx.CallChildAsync("echo", TestJobsManifest.JobChildEcho(new ChildEcho(21)))).ValueOrThrow();

    /// <summary>
    /// Waits on a child that answers "old" from its first execution and fails for good from any later one; the
    /// typed wait's throw then fails the job.
    /// </summary>
    [Job("job-parent-of-restarted-child", MaxAttempts = 1)]
    public static async Task<string> ParentOfRestartedChild(JobContext ctx, CancellationToken ct) =>
        (await ctx.CallChildAsync("restarted", TestJobsManifest.OldThenFailingProbe(new OldThenFailingInput(0)))).ValueOrThrow();

    [Job("job-parent-of-failing-child")]
    public static async Task<ChildOutcomeEntry> ParentOfFailingChild(JobContext ctx, CancellationToken ct)
    {
        var child = await ctx.EnqueueChildAsync("doomed", ctx.JobNamespace, "job-child-fail", JobPayload.None);
        return ChildOutcomeEntry.Of(await ctx.WaitChildAsync(child));
    }

    /// <summary>As <see cref="ParentOfFailingChild"/>, with the child's handle kept in a step: the replay after the wait reads it back without its id.</summary>
    [Job("job-parent-of-stored-child")]
    public static async Task<ChildOutcomeEntry> ParentOfStoredChild(JobContext ctx, CancellationToken ct)
    {
        var child = await ctx.RunStepAsync("spawn", () =>
            ctx.EnqueueChildAsync("doomed", ctx.JobNamespace, "job-child-fail", JobPayload.None)
        );
        return ChildOutcomeEntry.Of(await ctx.WaitChildAsync(child));
    }

    /// <summary>Starts a failing child that names this job's tenant itself, so the tenant's guard reads the child's start.</summary>
    [Job("job-parent-of-tenant-named-child")]
    public static async Task<ChildOutcomeEntry> ParentOfTenantNamedChild(JobContext ctx, CancellationToken ct)
    {
        var child = await ctx.EnqueueChildAsync("doomed", ctx.JobNamespace, "job-child-fail", JobPayload.None, o =>
            o.TenantName(ctx.TenantName!)
        );
        return ChildOutcomeEntry.Of(await ctx.WaitChildAsync(child));
    }

    [Job("job-parent-many")]
    public static async Task<ChildEchoResult> ParentMany(JobContext ctx, CancellationToken ct)
    {
        var a = await ctx.EnqueueChildAsync("a", new ChildEcho(1));
        var b = await ctx.EnqueueChildAsync("b", new ChildEcho(2));
        var c = await ctx.EnqueueChildAsync("c", new ChildEcho(3));
        var joined = await ctx.WaitChildrenAsync([a, b, c]);

        var sum = 0;
        foreach (var outcome in joined.Children)
        {
            sum += (await ctx.GetChildResultAsync<ChildEchoResult>(outcome.JobRef)).Doubled;
        }
        return new ChildEchoResult(sum);
    }

    [Job("job-parent-cross-namespace")]
    public static async Task<ChildOutcomeEntry> ParentCrossNamespace(CrossNamespaceStart input, JobContext ctx, CancellationToken ct)
    {
        var child = await ctx.EnqueueChildAsync("remote", input.ChildNamespace, "job-child-echo", JobPayload.Json(new ChildEcho(4)));
        return ChildOutcomeEntry.Of(await ctx.WaitChildAsync(child));
    }

    [Job("job-parent-fire-and-forget")]
    public static async Task ParentFireAndForget(JobContext ctx, CancellationToken ct)
    {
        await ctx.EnqueueChildAsync("orphan", new ChildEcho(5));
    }

    [Job("job-parent-cancel-self")]
    public static async Task ParentCancelSelf(JobContext ctx, CancellationToken ct)
    {
        await ctx.EnqueueChildAsync("held", ctx.JobNamespace, "job-wait-signal", JobPayload.None);
        await ctx.CancelAsync("superseded");
    }

    /// <summary>
    /// A tree that stores every name the engine gives a child: a called child, a map with a deadline whose second key is
    /// hashed, and a waited group with a deadline whose first member fails. The job then fails once, with the group's outcome.
    /// </summary>
    [Job("job-parent-of-tree", MaxAttempts = 1)]
    public static async Task ParentOfTree(JobContext ctx, CancellationToken ct)
    {
        (await ctx.CallChildAsync("echo", TestJobsManifest.JobChildEcho(new ChildEcho(21)))).ThrowIfFailed();
        _ = await ctx.MapAsync("items", (string[])["alpha", "Beta Gamma"], k => k, k => new ChildEcho(k.Length), TimeSpan.FromMinutes(5));
        var doomed = await ctx.EnqueueChildAsync("doomed", ctx.JobNamespace, "job-child-fail", JobPayload.None);
        var quick = await ctx.EnqueueChildAsync("quick", new ChildEcho(1));
        (await ctx.WaitChildrenAsync([doomed, quick], TimeSpan.FromMinutes(5))).ThrowIfAnyFailed();
    }
}
