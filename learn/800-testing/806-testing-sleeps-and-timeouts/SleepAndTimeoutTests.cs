// How to test a job that sleeps or waits with a time limit
// The test host makes a job's timer, or the time limit of its wait, due at once, so a test of a three-day sleep
// runs in milliseconds and still goes through the sleep. Run it with
// `dotnet test learn/800-testing/806-testing-sleeps-and-timeouts`.
using Acta.Testing;
using Xunit;

namespace Acta.Learn.TestingSleepsAndTimeouts;

public sealed class SleepAndTimeoutTests(ActaHostFixture acta) : ActaTestBase(acta)
{
    [Fact]
    public async Task The_reminder_goes_out_when_the_three_days_are_over()
    {
        var trial = await Jobs.EnqueueAsync(new StartTrial("ana@example.com"), ct: Ct);

        // The first attempt reaches the sleep and ends; the job is stored, waiting for its timer.
        Assert.Equal(ActaRunStatus.Suspended, await Host.RunOnceAsync(trial, Ct));

        // learn: 1. Make the sleep's timer due
        // The job under test, `trial-reminder`, sleeps three days under the timer name `trial-ends`.
        // `ForceTimerDueAsync` moves that one timer to now. Nothing sleeps and no clock is replaced: the next attempt
        // finds the three days over, as a worker would three days later.
        await Host.ForceTimerDueAsync(trial, "trial-ends", Ct);
        Assert.Equal(ActaRunStatus.Succeeded, await Host.RunOnceAsync(trial, Ct));
        // learn: end

        Assert.Equal("reminded ana@example.com", await trial.GetResultAsync<string>(Ct));
    }

    [Fact]
    public async Task An_order_nobody_pays_is_cancelled_when_the_day_is_over()
    {
        var order = await Jobs.EnqueueAsync(new AwaitPayment("o-17"), ct: Ct);

        Assert.Equal(ActaRunStatus.Suspended, await Host.RunOnceAsync(order, Ct));
        Assert.Equal(JobStatus.Suspended, (await order.GetStatusAsync(Ct))?.Status);

        // learn: 2. Make a wait's time limit due
        // The job under test, `await-payment`, waits one day for the signal `paid`. No test raises it.
        // `ForceWaitTimeoutDueAsync` ends that wait's day now, so the next attempt reads the wait as timed out and
        // takes the branch a real unpaid order takes.
        await Host.ForceWaitTimeoutDueAsync(order, "paid", Ct);
        Assert.Equal(ActaRunStatus.Succeeded, await Host.RunOnceAsync(order, Ct));
        // learn: end

        Assert.Equal("cancelled: not paid in time", await order.GetResultAsync<string>(Ct));
    }

    [Fact]
    public async Task An_order_paid_in_time_is_not_cancelled()
    {
        var order = await Jobs.EnqueueAsync(new AwaitPayment("o-18"), ct: Ct);

        Assert.Equal(ActaRunStatus.Suspended, await Host.RunOnceAsync(order, Ct));
        await Jobs.RaiseSignalAsync(order, "paid", ct: Ct);

        Assert.Equal(ActaRunStatus.Succeeded, await Host.RunOnceAsync(order, Ct));
        Assert.Equal("paid", await order.GetResultAsync<string>(Ct));
    }
}
