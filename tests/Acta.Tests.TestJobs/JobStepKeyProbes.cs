using System.Collections.Concurrent;
using Acta;

namespace TestJobs;

/// <summary>
/// What the step-key charge does besides recording its key: its first body throws after its effect, for a retry
/// (<c>ThrowOnce</c>) or for good (<c>FailForGood</c>); the handler resets its state before the step; or the handler
/// resets after the step and runs it again in the same execution (<c>ResetThenAgain</c>).
/// </summary>
public sealed record StepKeyPlan(bool ThrowOnce = false, bool FailForGood = false, bool ResetFirst = false, bool ResetThenAgain = false);

/// <summary>
/// Step-key probe handlers. Every body and check records the <see cref="StepContext.IdempotencyKey"/> it was handed, in
/// order per job id, so a spec compares the key of one pass with the next and with the key the step list reads back. A
/// body also records two discriminated keys. A spec can hold the job's first body after it records its key, to lose the
/// attempt before the step is recorded.
/// </summary>
public static class JobStepKeyProbes
{
    /// <summary>The per-period step's name: a permanent job names a step for the period it charges.</summary>
    public const string PeriodStep = "charge-2026-11";

    public static readonly ConcurrentDictionary<long, ConcurrentQueue<string>> BodyKeys = new();

    public static readonly ConcurrentDictionary<long, ConcurrentQueue<string>> CheckKeys = new();

    /// <summary>The keys a body made for its capture and its refund, per job id, in order.</summary>
    public static readonly ConcurrentDictionary<long, ConcurrentQueue<(string Capture, string Refund)>> DiscriminatedKeys = new();

    private static readonly ConcurrentDictionary<long, (TaskCompletionSource Entered, TaskCompletionSource Release)> BodyHolds = new();

    /// <summary>Holds the job's next body once it has recorded its key, until the spec releases it.</summary>
    public static (Task Entered, Action Release) HoldNextBody(long jobId)
    {
        var hold = (
            Entered: new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            Release: new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        );
        BodyHolds[jobId] = hold;
        return (hold.Entered.Task, () => hold.Release.TrySetResult());
    }

    // Records the key a body was handed and answers how many bodies of the job have run.
    private static async Task<int> RecordBodyAsync(JobContext ctx, StepContext step, CancellationToken ct)
    {
        var keys = BodyKeys.GetOrAdd(ctx.JobId, static _ => new());
        keys.Enqueue(step.IdempotencyKey);
        DiscriminatedKeys
            .GetOrAdd(ctx.JobId, static _ => new())
            .Enqueue((step.IdempotencyKeyFor("capture"), step.IdempotencyKeyFor("refund")));
        if (BodyHolds.TryRemove(ctx.JobId, out var hold))
        {
            hold.Entered.TrySetResult();
            await hold.Release.Task.WaitAsync(ct);
        }
        return keys.Count;
    }

    // An ordinary charge whose plan says what else its handler and its first body do.
    [Job("job-step-key", MaxAttempts = 3, Backoff = "0s")]
    public static async Task StepKey(StepKeyPlan plan, JobContext ctx, CancellationToken ct)
    {
        if (plan.ResetFirst)
        {
            await ctx.ResetStateAsync(ct);
        }

        await ChargeAsync(plan, ctx, ct);
        if (plan.ResetThenAgain)
        {
            await ctx.ResetStateAsync(ct);
            await ChargeAsync(plan, ctx, ct);
        }
    }

    private static Task ChargeAsync(StepKeyPlan plan, JobContext ctx, CancellationToken ct) =>
        ctx.RunStepAsync(
            "charge",
            async (step, ct) =>
            {
                var n = await RecordBodyAsync(ctx, step, ct);
                if (n == 1 && plan.ThrowOnce)
                {
                    throw new TimeoutException("The reply was lost after the charge applied.");
                }
                if (n == 1 && plan.FailForGood)
                {
                    throw new NotSupportedException("The provider refused the charge's reply.");
                }
            },
            ct
        );

    // A charge with a check: the first body applies its effect and throws, so the retry asks the check, which finds it.
    [Job("job-step-key-check", MaxAttempts = 3, Backoff = "0s")]
    public static Task<string> StepKeyCheck(JobContext ctx, CancellationToken ct) =>
        ctx.RunStepWithCheckAsync(
            "charge",
            async (step, ct) =>
            {
                await RecordBodyAsync(ctx, step, ct);
                throw new TimeoutException("The reply was lost after the charge applied.");
            },
            (step, ct) =>
            {
                CheckKeys.GetOrAdd(ctx.JobId, static _ => new()).Enqueue(step.IdempotencyKey);
                return Task.FromResult<string?>("receipt");
            },
            ct
        );

    // An at-most-once charge whose body always fails, which fails the step and the job for good.
    [Job("job-step-key-at-most-once")]
    public static Task StepKeyAtMostOnce(JobContext ctx, CancellationToken ct) =>
        ctx.RunStepAsync(
            "charge",
            async (step, ct) =>
            {
                await RecordBodyAsync(ctx, step, ct);
                throw new InvalidOperationException("The card was declined.");
            },
            o => o.AtMostOnce(),
            ct
        );

    // A permanent job's per-period charge: the first body throws, which fails the firing with one attempt, and a later
    // firing finds the step started and runs it again.
    [Job("job-step-key-period", MaxAttempts = 1)]
    [Schedule("daily", Cron.Daily)]
    public static Task StepKeyPeriod(JobContext ctx, CancellationToken ct) =>
        ctx.RunStepAsync(
            PeriodStep,
            async (step, ct) =>
            {
                if (await RecordBodyAsync(ctx, step, ct) == 1)
                {
                    throw new TimeoutException("The reply was lost after the charge applied.");
                }
            },
            ct
        );

    // A permanent job that charges and resets its state as its last action, so each firing starts the step afresh.
    [Job("job-step-key-reset")]
    [Schedule("daily", Cron.Daily)]
    public static async Task StepKeyReset(JobContext ctx, CancellationToken ct)
    {
        await ctx.RunStepAsync("charge", async (step, ct) => await RecordBodyAsync(ctx, step, ct), ct);
        await ctx.ResetStateAsync(ct);
    }
}
