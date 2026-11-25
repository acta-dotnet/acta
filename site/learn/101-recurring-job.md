# How to run a job on a repeating schedule

`[Schedule]` with a cron makes one permanent job that fires on that cadence, with nothing to enqueue.

## 1. Put a schedule on the job

`[Schedule]` takes a name and a cron, here one of the `Cron` constants, read in UTC unless `TimeZoneId` says otherwise. One permanent job fires on the cadence, and the count each firing returns replaces the result the last one stored. `EventRecording = Failures` keeps a frequent schedule from writing an event for every firing that succeeds, and the build warns when a schedule faster than once a minute leaves it out. Nothing enqueues a scheduled job, so its input is an empty record.

The lines that matter:

```csharp
[Job("purge-stale-sessions", EventRecording = EventRecordingCode.Failures)]
[Schedule("every-15-seconds", Cron.Every15Seconds)]
```

In `recurring-job.cs` (excerpt):

```csharp
public sealed class PurgeStaleSessionsJob
{
    [Job("purge-stale-sessions", EventRecording = EventRecordingCode.Failures)]
    [Schedule("every-15-seconds", Cron.Every15Seconds)]
    public async Task<int> Handle(PurgeStaleSessions input, JobContext context, CancellationToken ct)
    {
        await Task.Delay(100, ct);
        var purged = Random.Shared.Next(0, 25);
        Console.WriteLine(
            $"{DateTime.UtcNow:HH:mm:ss} UTC [{string.Join(", ", context.TriggeringSchedules.Select(s => s.ScheduleName))}] purged {purged} stale sessions"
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
- A permanent job keeps its step results from one firing to the next, so a step that succeeded answers the next firing from its record. End the handler with `await ctx.ResetStateAsync(ct)`, as its last action, and each firing starts clean. A step named per firing, `$"send.f{ctx.FiringId:N}"`, also runs every time, but each firing then leaves a step row that is kept as long as the job, and a permanent job lives as long as its schedule.
- The handler does its bounded work and returns. Never loop inside it: the schedule brings the next firing.
- A job on a schedule runs across every deploy, for as long as the application lives. The name in `[Job("purge-stale-sessions")]` and the namespace in `Run<RecurringJobs>("recurring-job")` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/100-scheduling/101-recurring-job/recurring-job.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to run a job every day at a set hour in your time zone](/learn/104-timezone-schedule.md)
