// The job under test: a plan charged once a month by a permanent job that resets its state after each firing.

[assembly: Acta.JobNamespace("crash-after-reset")]

namespace Acta.Learn.CrashAfterReset;

/// <summary>
/// The payment provider, as the job calls it. The key is what tells the provider a repeated request from a new one.
/// </summary>
public interface IPayments
{
    Task<string> ChargeAsync(string customer, int amountCents, string idempotencyKey, CancellationToken ct);
}

/// <summary>A place a test can hold the handler at. This class holds nothing.</summary>
public class Pause
{
    public virtual Task AfterResetAsync(CancellationToken ct) => Task.CompletedTask;
}

public sealed class ChargePlanJob(IPayments payments, Pause pause)
{
    // learn: 1. Name the charge by its firing, and reset last
    // The firing's id is in the step's name, so each month's charge is a step of its own with a key of its own.
    // The key is made from the job and that name and from nothing else, so it is the same on every attempt of the
    // firing, also on one that runs after `ResetStateAsync` cleared the step's record.
    [Job("charge-plan", ScheduledDelivery = ScheduledDelivery.Permanent)]
    [Schedule("monthly", "0 0 1 * *")]
    public async Task Charge(JobContext ctx, CancellationToken ct)
    {
        await ctx.RunStepAsync($"charge.f{ctx.FiringId:N}", step => payments.ChargeAsync("cus_ada", 9_00, step.IdempotencyKey, ct));

        await ctx.ResetStateAsync();
        // learn: end

        // learn: 2. Give the test a line to hold the handler at
        // The reset has committed and the firing is not yet recorded as done. A worker that dies here is the case
        // under test. `Pause` does nothing in the application; the test registers one that waits.
        await pause.AfterResetAsync(ct);
        // learn: end
    }
}
