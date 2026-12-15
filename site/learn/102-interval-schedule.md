# How to replace a timer loop with an interval schedule

An interval schedule, such as `10s`, runs a job at a fixed gap, where a timer loop in a hosted service would otherwise stand.

## 1. Give the schedule an interval instead of a cron

A schedule can be cron or an interval duration - the human form ("10s") or ISO 8601 ("PT10S", and calendar forms like "P1D"). An interval has no wall-clock anchor, so it ignores TimeZoneId.

The lines that matter:

```csharp
[Schedule("every-10-seconds", "10s")]
```

In `interval-schedule.cs` (excerpt):

```csharp
public sealed class HeartbeatJob
{
    [Job("heartbeat", EventRecording = EventRecording.Failures, JobRetention = "1d")]
    [Schedule("every-10-seconds", "10s")]
    public void Handle(Heartbeat input) => Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} UTC heartbeat");
}
```

## 2. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/100-scheduling/102-interval-schedule
```

Its output must contain:

```text
 heartbeat
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- An interval steps on the grid of its anchor, the deploy that introduced it, and never drifts. A duration's largest unit is the day: write a month or a year as a cron.
- A job on a schedule runs across every deploy, for as long as the application lives. The name in `[Job("heartbeat")]` and the namespace in `[assembly: JobNamespace("interval-schedule")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/100-scheduling/102-interval-schedule/interval-schedule.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to give one job several schedules](/learn/103-multiple-schedules.md)
