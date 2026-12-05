// The two jobs under test: one sleeps for days, one waits a day for a signal.

namespace Acta.Learn.TestingSleepsAndTimeouts;

public sealed record StartTrial(string Email);

public sealed record AwaitPayment(string OrderId);

public static class TrialJobs
{
    [Job("trial-reminder")]
    public static async Task<string> Remind(StartTrial trial, JobContext ctx)
    {
        await ctx.SleepAsync("trial-ends", TimeSpan.FromDays(3));
        return $"reminded {trial.Email}";
    }

    [Job("await-payment")]
    public static async Task<string> Await(AwaitPayment order, JobContext ctx)
    {
        var paid = await ctx.WaitSignalAsync("paid", TimeSpan.FromDays(1));
        return paid.TimedOut ? "cancelled: not paid in time" : "paid";
    }
}
