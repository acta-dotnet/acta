using Acta;

namespace TestJobs;

/// <summary>A typed signal payload used by the signal conformance probes.</summary>
public sealed record ReviewDecision(bool Approved, string? Comment);

/// <summary>
/// Durable-signal probe handlers. Handlers restart from the top on every attempt, so each writes its
/// observable variables on the path it actually reaches; the wait returns once the checkpoint is Set.
/// </summary>
public static class JobSignalProbes
{
    [Job("job-wait-signal")]
    public static async Task WaitSignal(JobContext ctx, CancellationToken ct)
    {
        await ctx.SetVariableAsync("ran.before", true);
        await ctx.WaitSignalAsync("go");
        await ctx.SetVariableAsync("ran.after", true);
    }

    // Resets on the way out of its wait, as a finally around a whole handler does.
    [Job("job-wait-signal-then-reset")]
    public static async Task WaitSignalThenReset(JobContext ctx, CancellationToken ct)
    {
        try
        {
            await ctx.WaitSignalAsync("go");
        }
        finally
        {
            await ctx.ResetStateAsync();
        }
    }

    // Reads one signal twice in a pass, then waits on another, so a replay reads the first again. It answers what its
    // first pass read, then what the pass that finished read.
    [Job("job-wait-signal-twice")]
    public static async Task<string> WaitSignalTwice(JobContext ctx, CancellationToken ct)
    {
        var first = await ctx.WaitSignalAsync<ReviewDecision>("review");
        var second = await ctx.WaitSignalAsync<ReviewDecision>("review");
        var read = $"{first!.Comment}|{second!.Comment}";
        var firstPass = await ctx.GetOrSetVariableAsync("first-pass", () => read);
        await ctx.WaitSignalAsync("go");
        return $"{firstPass} then {read}";
    }

    [Job("job-wait-signal-typed")]
    public static async Task<ReviewDecision> WaitSignalTyped(JobContext ctx, CancellationToken ct)
    {
        var decision = await ctx.WaitSignalAsync<ReviewDecision>("review");
        return decision!;
    }
}
