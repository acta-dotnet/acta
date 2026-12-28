using System.Collections.Concurrent;
using Acta;

namespace TestJobs;

/// <summary>What <c>ctx.FailureCount</c> answered at every execution, keyed by job id and execution number.</summary>
public static class FailureCountProbe
{
    public static readonly ConcurrentDictionary<(long JobId, long ExecutionNumber), int> Reads = new();

    // Executions 1 and 3 poll, 2 and 4 fail, and every later one succeeds.
    [Job("failure-count", MaxAttempts = 3, Backoff = "0s")]
    public static async Task Run(JobContext ctx)
    {
        Reads[(ctx.JobId, ctx.ExecutionNumber)] = ctx.FailureCount;
        switch (ctx.ExecutionNumber)
        {
            case 1 or 3:
                await ctx.RescheduleAsync(TimeSpan.Zero, "not ready");
                break;
            case 2 or 4:
                throw new InvalidOperationException("the printer is offline");
        }
    }
}
