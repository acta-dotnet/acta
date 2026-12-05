# How to run a job for past periods

A backfill is one job for each missed period: the period is the job's input, and a key made from the period makes asking twice harmless.

## 1. Enqueue one job for each period, under a key made from the period

The day is in the job's input, so each day is a job of its own to watch and retry. `PerDay` makes the key from the store and the day and nothing about the request, so a second request for a day answers the job the first one made. It is the key an everyday `PerDay("reconcile-day", store)` makes on that day. The correlation key marks every job this request made, for whoever looks for them later. For thousands of periods, send them in batches with `EnqueueJobsAsync`.

The lines that matter:

```csharp
foreach (var day in missed)
{
    asked.Add(
        await jobs.EnqueueAsync(new ReconcileDay(store, day), o =>
            o.IdempotencyKey(IdempotencyKey.PerDay("reconcile-day", store, day)).CorrelationKey($"backfill:{requestId}")
        )
    );
}
```

In `backfill-past-periods.cs` (excerpt):

```csharp
async Task<List<JobHandle>> BackfillAsync(string requestId)
{
    var asked = new List<JobHandle>();

    foreach (var day in missed)
    {
        asked.Add(
            await jobs.EnqueueAsync(new ReconcileDay(store, day), o =>
                o.IdempotencyKey(IdempotencyKey.PerDay("reconcile-day", store, day)).CorrelationKey($"backfill:{requestId}")
            )
        );
    }
    return asked;
}
```

## 2. The job it acts on

`backfill-past-periods.cs` (excerpt):

```csharp
public sealed class ReconcileDayJob(FakeLedger ledger)
{
    [Job("reconcile-day")]
    public Task Handle(ReconcileDay period, CancellationToken ct)
    {
        ledger.Reconcile(period.Day);
        return Task.CompletedTask;
    }
}
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/100-scheduling/116-backfill-past-periods
```

Its output must contain:

```text
First request made 7 jobs
Second request made 0 jobs
Reconciled 7 days, each once: True
Jobs found by the first request's correlation key: 7
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- Acta has no backfill call of its own. A backfill is ordinary jobs, one for each period, with the period in the input.
- The idempotency key names the period, here the store and the day, and nothing about who asked. A second request for the same period answers the first job instead of making another.
- Make the key the way the everyday enqueue makes it. `IdempotencyKey.PerDay("reconcile-day", store, day)` is the key `PerDay("reconcile-day", store)` makes on that day, so a backfill does not repeat a day the daily enqueue already did.
- The correlation key names the request. It is how someone finds every job of one backfill later, on the dashboard or with `ListAsync`.
- A schedule that runs the same work every night keeps its own times while a backfill runs. Neither waits for the other, so decide whether the nightly run should stay on.
- Before a large backfill, try a small range first, and check that finished jobs are kept long enough for the audit you will need.
- The name in `[Job("reconcile-day")]` and the namespace in `[assembly: JobNamespace("backfill-past-periods")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `ReconcileDay` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `reconcile-day-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## Check yourself

1. Two operators each ask for the same week to be backfilled, a day apart. How many jobs reconcile each day?
   - a) Two: each request makes its own
   - b) One: the second request answers the first one's jobs
   - c) None: the second request cancels the first
   - Answer: b. The key names the store and the day, not the request, so both requests name the same job.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/100-scheduling/116-backfill-past-periods/backfill-past-periods.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to run a schedule only in production](/learn/117-schedule-per-environment.md)
