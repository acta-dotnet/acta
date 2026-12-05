# How to make every occurrence its own job

`ScheduledDelivery = PerOccurrence` makes each occurrence a root job of its own, with its own ref, retries, result, and retention. `MaxOutstanding` bounds how many may be unfinished at once.

## 1. Deliver each occurrence as a job of its own

Each occurrence is an ordinary root job with a ref, retries, and result of its own. `MaxOutstanding` bounds how many may be unfinished at once, and a full schedule set to `Skip` passes over an occurrence, audited as `schedule.skipped` with the reason `capacity`. Unset, `MaxOutstanding` is 1 and `FullBehavior` is `Wait`, which holds an occurrence until one finishes. The body here only counts how many run at once; a job of your own does the occurrence's work there.

The lines that matter:

```csharp
[Job(
    "import-files",
    ScheduledDelivery = ScheduledDeliveryCode.PerOccurrence,
    EventRecording = EventRecordingCode.Audit,
    JobRetention = "1d"
)]
[Schedule("every-second", "PT1S", MaxOutstanding = 2, FullBehavior = ScheduleFullBehaviorCode.Skip)]
```

In `per-occurrence-delivery.cs` (excerpt):

```csharp
public static int AtOnce => Volatile.Read(ref _atOnce);

public static int MostAtOnce => Volatile.Read(ref _mostAtOnce);

public static void Release() => Gate.TrySetResult();

[Job(
    "import-files",
    ScheduledDelivery = ScheduledDeliveryCode.PerOccurrence,
    EventRecording = EventRecordingCode.Audit,
    JobRetention = "1d"
)]
[Schedule("every-second", "PT1S", MaxOutstanding = 2, FullBehavior = ScheduleFullBehaviorCode.Skip)]
public async Task Import(JobContext ctx, CancellationToken ct)
{
    lock (Counting)
    {
        _mostAtOnce = Math.Max(_mostAtOnce, ++_atOnce);
    }
    try
    {
        await Gate.Task.WaitAsync(ct);
        Finished.Enqueue(ctx.JobRef);
    }
    finally
    {
        lock (Counting)
        {
            _atOnce--;
        }
    }
}
```

## 2. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/100-scheduling/110-per-occurrence-delivery
```

Its output must contain:

```text
different jobs, one per occurrence
at most 2 were unfinished at once
were skipped while full, each audited as schedule.skipped with the reason capacity
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- Under `PerOccurrence` each occurrence is a fresh ordinary job with the definition's default input and its own steps, retries, result and retention.
- A job on a schedule runs across every deploy, for as long as the application lives. The name in `[Job("import-files")]` is stored with every job. Treat it as permanent once jobs exist under it: a job stored under a name no handler carries stays Ready, and nothing runs it.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/100-scheduling/110-per-occurrence-delivery/per-occurrence-delivery.cs)

Verified with every Acta release

`UseLocalDatabase` and `LearnLab` are helpers of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to decide what a failed firing does to its schedule](/learn/111-firing-failure-policy.md)
