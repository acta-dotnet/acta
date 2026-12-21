using System.Collections.Concurrent;
using Acta;

namespace TestJobs;

/// <summary>
/// What the step-key charge does besides recording its key: its first body throws after its effect, for a retry
/// (<c>ThrowOnce</c>) or for good (<c>FailForGood</c>); the handler resets its state before the step; or the handler
/// resets after the step and runs it again in the same execution (<c>ResetThenAgain</c>); or the step stores its start
/// (<c>RecordStart</c>); or, from the job's second execution on, the step stores its start (<c>RecordStartLater</c>)
/// or runs at most once (<c>AtMostOnceLater</c>), as a deploy between two tries leaves it.
/// </summary>
public sealed record StepKeyPlan(
    bool ThrowOnce = false,
    bool FailForGood = false,
    bool ResetFirst = false,
    bool ResetThenAgain = false,
    bool RecordStart = false,
    bool RecordStartLater = false,
    bool AtMostOnceLater = false
);

/// <summary>
/// Step-key probe handlers. Every body records the <see cref="StepContext.IdempotencyKey"/> it was handed, in
/// order per job id, so a spec compares the key of one pass with the next and with the key the step list reads back. A
/// body also records two discriminated keys. A spec can hold the job's first body after it records its key, to lose the
/// attempt before the step is recorded, and can hold the firing-named job after its reset, to lose the attempt before
/// its completion.
/// </summary>
public static class JobStepKeyProbes
{
    /// <summary>The per-period step's name: a permanent job names a step for the period it charges.</summary>
    public const string PeriodStep = "charge-2026-11";

    public static readonly ConcurrentDictionary<long, ConcurrentQueue<string>> BodyKeys = new();

    /// <summary>The keys a body made for its capture and its refund, per job id, in order.</summary>
    public static readonly ConcurrentDictionary<long, ConcurrentQueue<(string Capture, string Refund)>> DiscriminatedKeys = new();

    private static readonly Holds BodyHolds = new();
    private static readonly Holds ResetHolds = new();

    /// <summary>Holds the job's next body once it has recorded its key, until the spec releases it.</summary>
    public static (Task Entered, Action Release) HoldNextBody(long jobId) => BodyHolds.Add(jobId);

    /// <summary>Holds the firing-named job's next execution once its reset has committed, until the spec releases it.</summary>
    public static (Task Entered, Action Release) HoldAfterReset(long jobId) => ResetHolds.Add(jobId);

    // Records the key a body was handed and answers how many bodies of the job have run.
    private static async Task<int> RecordBodyAsync(JobContext ctx, StepContext step, CancellationToken ct)
    {
        var keys = BodyKeys.GetOrAdd(ctx.JobId, static _ => new());
        keys.Enqueue(step.IdempotencyKey);
        DiscriminatedKeys
            .GetOrAdd(ctx.JobId, static _ => new())
            .Enqueue((step.IdempotencyKeyFor("capture"), step.IdempotencyKeyFor("refund")));
        await BodyHolds.PassAsync(ctx.JobId, ct);
        return keys.Count;
    }

    // An ordinary charge whose plan says what else its handler and its first body do.
    [Job("job-step-key", MaxAttempts = 3, Backoff = "0s")]
    public static async Task StepKey(StepKeyPlan plan, JobContext ctx, CancellationToken ct)
    {
        if (plan.ResetFirst)
        {
            await ctx.ResetStateAsync();
        }

        await ChargeAsync(plan, ctx, ct);
        if (plan.ResetThenAgain)
        {
            await ctx.ResetStateAsync();
            await ChargeAsync(plan, ctx, ct);
        }
    }

    private static Task ChargeAsync(StepKeyPlan plan, JobContext ctx, CancellationToken ct)
    {
        var later = ctx.ExecutionNumber > 1;
        return ctx.RunStepAsync(
            "charge",
            async step =>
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
            atMostOnce: plan.AtMostOnceLater && later,
            recordStart: plan.RecordStart || (plan.RecordStartLater && later)
        );
    }

    // An at-most-once charge whose body always fails, which fails the step and the job for good.
    [Job("job-step-key-at-most-once")]
    public static Task StepKeyAtMostOnce(JobContext ctx, CancellationToken ct) =>
        ctx.RunStepAsync(
            "charge",
            async step =>
            {
                await RecordBodyAsync(ctx, step, ct);
                throw new InvalidOperationException("The card was declined.");
            },
            atMostOnce: true
        );

    // A permanent job's per-period charge: the first body throws, which fails the firing with one attempt, and a later
    // firing finds no record of the step and runs it again.
    [Job("job-step-key-period", MaxAttempts = 1, ScheduledDelivery = ScheduledDelivery.Permanent)]
    [Schedule("daily", "0 0 * * *")]
    public static Task StepKeyPeriod(JobContext ctx, CancellationToken ct) => ctx.RunStepAsync(PeriodStep, async step =>
        {
            if (await RecordBodyAsync(ctx, step, ct) == 1)
            {
                throw new TimeoutException("The reply was lost after the charge applied.");
            }
        });

    // A permanent job that charges under one step name and resets its state as its last action, so each firing runs the
    // step afresh.
    [Job("job-step-key-reset", ScheduledDelivery = ScheduledDelivery.Permanent)]
    [Schedule("daily", "0 0 * * *")]
    public static async Task StepKeyReset(JobContext ctx, CancellationToken ct)
    {
        await ctx.RunStepAsync("charge", async step => await RecordBodyAsync(ctx, step, ct));
        await ctx.ResetStateAsync();
    }

    // A permanent job that names its charge by the firing and resets its state as its last action.
    [Job("job-step-key-firing", ScheduledDelivery = ScheduledDelivery.Permanent)]
    [Schedule("daily", "0 0 * * *")]
    public static async Task StepKeyFiring(JobContext ctx, CancellationToken ct)
    {
        await ctx.RunStepAsync($"charge.f{ctx.FiringId:N}", async step => await RecordBodyAsync(ctx, step, ct));
        await ctx.ResetStateAsync();
        await ResetHolds.PassAsync(ctx.JobId, ct);
    }

    /// <summary>One place a spec can hold a job at, per job id: the job says it arrived, then waits for the release.</summary>
    private sealed class Holds
    {
        private readonly ConcurrentDictionary<long, (TaskCompletionSource Entered, TaskCompletionSource Release)> _byJob = new();

        public (Task Entered, Action Release) Add(long jobId)
        {
            var hold = (
                Entered: new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
                Release: new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            );
            _byJob[jobId] = hold;
            return (hold.Entered.Task, () => hold.Release.TrySetResult());
        }

        public async Task PassAsync(long jobId, CancellationToken ct)
        {
            if (_byJob.TryRemove(jobId, out var hold))
            {
                hold.Entered.TrySetResult();
                await hold.Release.Task.WaitAsync(ct);
            }
        }
    }
}
