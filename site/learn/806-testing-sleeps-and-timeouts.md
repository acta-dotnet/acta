# How to test a job that sleeps or waits with a time limit

The test host makes a job's timer, or the time limit of its wait, due at once, so a test of a three-day sleep runs in milliseconds and still goes through the sleep. Run it with `dotnet test learn/800-testing/806-testing-sleeps-and-timeouts`.

## 1. Make the sleep's timer due

The job under test, `trial-reminder`, sleeps three days under the timer name `trial-ends`. `ForceTimerDueAsync` moves that one timer to now. Nothing sleeps and no clock is replaced: the next attempt finds the three days over, as a worker would three days later.

The lines that matter:

```csharp
await Host.ForceTimerDueAsync(trial, "trial-ends", Ct);
Assert.Equal(ActaRunStatus.Completed, await Host.RunOnceAsync(trial, Ct));
```

In `SleepAndTimeoutTests.cs` (excerpt):

```csharp
[Fact]
public async Task The_reminder_goes_out_when_the_three_days_are_over()
{
    var trial = await Jobs.EnqueueAsync(new StartTrial("ana@example.com"), ct: Ct);

    // The first attempt reaches the sleep and ends; the job is stored, waiting for its timer.
    Assert.Equal(ActaRunStatus.Rearmed, await Host.RunOnceAsync(trial, Ct));

    await Host.ForceTimerDueAsync(trial, "trial-ends", Ct);
    Assert.Equal(ActaRunStatus.Completed, await Host.RunOnceAsync(trial, Ct));

    Assert.Equal("reminded ana@example.com", await trial.GetResultAsync<string>(Ct));
}
```

## 2. Make a wait's time limit due

The job under test, `await-payment`, waits one day for the signal `paid`. No test raises it. `ForceWaitTimeoutDueAsync` ends that wait's day now, so the next attempt reads the wait as timed out and takes the branch a real unpaid order takes.

The lines that matter:

```csharp
await Host.ForceWaitTimeoutDueAsync(order, "paid", Ct);
Assert.Equal(ActaRunStatus.Completed, await Host.RunOnceAsync(order, Ct));
```

In `SleepAndTimeoutTests.cs` (excerpt):

```csharp
[Fact]
public async Task An_order_nobody_pays_is_cancelled_when_the_day_is_over()
{
    var order = await Jobs.EnqueueAsync(new AwaitPayment("o-17"), ct: Ct);

    Assert.Equal(ActaRunStatus.Rearmed, await Host.RunOnceAsync(order, Ct));
    Assert.Equal(JobStatusCode.Suspended, (await order.GetStatusAsync(Ct))?.Status);

    await Host.ForceWaitTimeoutDueAsync(order, "paid", Ct);
    Assert.Equal(ActaRunStatus.Completed, await Host.RunOnceAsync(order, Ct));

    Assert.Equal("cancelled: not paid in time", await order.GetResultAsync<string>(Ct));
}
```

## 3. Run it

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet test learn/800-testing/806-testing-sleeps-and-timeouts
```

Runs as a test. This program is a test project: it passes or fails with the test suite.

## Remember

- `"trial-ends"` names the timer the reminder sleeps on, and `"paid"` the signal the order waits for. A test that renames one is testing a different job from the one already stored.
- A job that sleeps or waits can stay stored for days. The names in `[Job("trial-reminder")]` and `[Job("await-payment")]` and the namespace in `[assembly: JobNamespace("testing-sleeps-and-timeouts")]` are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `ForceTimerDueAsync` makes a job's sleep due now, and `ForceWaitTimeoutDueAsync` the time limit of its wait. Each takes the job and the name of the timer or the signal.
- Neither runs the job. `RunOnceAsync` drives the next attempt, so the test still decides when the job moves.
- These are calls on the test host. Production code has no way to skip a sleep.

## Check yourself

1. A test calls `ForceTimerDueAsync` and then asserts the job's result, with no `RunOnceAsync` between them. What does it see?
   - a) The result: making the timer due finishes the job
   - b) No result yet: the job is still waiting to be run
   - c) An exception, because the timer was already due
   - Answer: b. `ForceTimerDueAsync` only moves the timer to now. The job runs when the test drives it with `RunOnceAsync`, and that attempt finds the sleep over.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/tree/main/learn/800-testing/806-testing-sleeps-and-timeouts)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to test the shipping app](/learn/803-first-job-tests.md)
