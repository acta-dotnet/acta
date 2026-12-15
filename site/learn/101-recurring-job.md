# How to run a job on a repeating schedule

`[Schedule]` with a cron admits each due occurrence as a job on that cadence, with nothing to enqueue.

## 1. Put a schedule on the job

`[Schedule]` takes a name and a cron (six fields when seconds are included, five otherwise), read in UTC unless `TimeZoneId` says otherwise. By default each firing is its own root job (`PerOccurrence`) with its own retries, result, and retention; `EventRecording = Failures` and `JobRetention = "1d"` bound what a schedule faster than once a minute keeps, or the build warns. Nothing enqueues a scheduled job, so the handler takes no input.

The lines that matter:

```csharp
[Job("purge-stale-sessions", EventRecording = EventRecording.Failures, JobRetention = "1d")]
[Schedule("every-15-seconds", "*/15 * * * * *")]
```

In `recurring-job.cs` (excerpt):

```csharp
public sealed class PurgeStaleSessionsJob
{
    [Job("purge-stale-sessions", EventRecording = EventRecording.Failures, JobRetention = "1d")]
    [Schedule("every-15-seconds", "*/15 * * * * *")]
    public async Task<int> Handle(JobContext ctx, CancellationToken ct)
    {
        await Task.Delay(100, ct);
        var purged = Random.Shared.Next(0, 25);
        Console.WriteLine(
            $"{DateTime.UtcNow:HH:mm:ss} UTC [{string.Join(", ", ctx.TriggeringSchedules.Select(s => s.ScheduleName))}] purged {purged} stale sessions"
        );
        return purged;
    }
}
```

## 2. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/100-scheduling/101-recurring-job
```

Its output must contain:

```text
[every-15-seconds] purged
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- A schedule is written by a deploy: `jobs migrate` or `jobs deploy` in production, the development start on your own machine.
- By default (`PerOccurrence`), every firing is its own root job with its own steps, retries, result, and retention. Declare `ScheduledDelivery = ScheduledDelivery.Permanent` when a job should share one permanent row and cursor across firings ([keep a system in sync](/learn/109-continuous-synchronization.md), [start each firing clean](/learn/214-reset-state.md)).
- The handler does its bounded work and returns. Never loop inside it: the schedule brings the next firing.
- A job on a schedule runs across every deploy, for as long as the application lives. The name in `[Job("purge-stale-sessions")]` and the namespace in `[assembly: JobNamespace("recurring-job")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/100-scheduling/101-recurring-job/recurring-job.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to run a job every day at a set hour in your time zone](/learn/104-timezone-schedule.md)
