using Acta;

namespace TestJobs;

/// <summary>Jobs whose spans <c>JobTraceSpec</c> reads: a parent that runs a step and starts a child, a leaf, and a job whose step fails.</summary>
public static class TraceProbes
{
    [Job("trace-parent")]
    public static async Task Parent(JobContext ctx, CancellationToken ct)
    {
        await ctx.RunStepAsync("prepare", step => Task.FromResult(1));
        await ctx.EnqueueChildAsync("leaf", ctx.JobNamespace, "trace-leaf", JobPayload.None);
    }

    [Job("trace-leaf")]
    public static void Leaf() { }

    [Job("trace-failing-step")]
    public static Task FailingStep(JobContext ctx, CancellationToken ct) =>
        ctx.RunStepAsync("charge", step => Task.FromException<int>(new InvalidOperationException("card declined")));
}
