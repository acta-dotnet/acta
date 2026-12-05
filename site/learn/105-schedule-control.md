# How to pause and resume a schedule

`jobs.Schedules` pauses a schedule from outside the handler, for good or until an instant, and resumes it.

## 1. Name the schedule

A schedule is named by its namespace, its job, and its own name. The development start deploys the schedule before the worker starts, so its row exists once StartAsync returns.

The lines that matter:

```csharp
var lookup = new ScheduleLookup("schedule-control", "hourly-report", "every-hour");
```

In `schedule-control.cs` (excerpt):

```csharp
using var host = builder.Build();
await host.StartAsync();

var schedules = host.Services.GetRequiredService<IJobs>().Schedules;

var lookup = new ScheduleLookup("schedule-control", "hourly-report", "every-hour");

Console.WriteLine("Pausing schedule indefinitely...");

var r1 = await schedules.PauseAsync(lookup, untilUtc: null, reasonMessage: "maintenance window");
Console.WriteLine($"After indefinite pause: status={r1.Status} next-run={r1.NextOccurrenceAtUtc?.ToString("O") ?? "(none)"}");
```

## 2. Pause it until someone resumes it

An indefinite pause: the schedule does not fire until an operator explicitly resumes it.

The lines that matter:

```csharp
var r1 = await schedules.PauseAsync(lookup, untilUtc: null, reasonMessage: "maintenance window");
```

In `schedule-control.cs` (excerpt):

```csharp
var schedules = host.Services.GetRequiredService<IJobs>().Schedules;

var lookup = new ScheduleLookup("schedule-control", "hourly-report", "every-hour");

Console.WriteLine("Pausing schedule indefinitely...");

var r1 = await schedules.PauseAsync(lookup, untilUtc: null, reasonMessage: "maintenance window");
Console.WriteLine($"After indefinite pause: status={r1.Status} next-run={r1.NextOccurrenceAtUtc?.ToString("O") ?? "(none)"}");

var resumeAt = DateTime.UtcNow.AddHours(2);
Console.WriteLine($"Replacing with timed pause until {resumeAt:O}...");
var r2 = await schedules.PauseAsync(lookup, untilUtc: resumeAt, reasonMessage: "drain window");
Console.WriteLine($"After timed pause: status={r2.Status} paused-until={r2.PausedUntilUtc?.ToString("O") ?? "(none)"}");
```

## 3. Or pause it until an instant

A timed pause: the scheduler resumes the schedule by itself when the timestamp passes.

The lines that matter:

```csharp
var resumeAt = DateTime.UtcNow.AddHours(2);
Console.WriteLine($"Replacing with timed pause until {resumeAt:O}...");
var r2 = await schedules.PauseAsync(lookup, untilUtc: resumeAt, reasonMessage: "drain window");
```

In `schedule-control.cs` (excerpt):

```csharp
Console.WriteLine("Pausing schedule indefinitely...");

var r1 = await schedules.PauseAsync(lookup, untilUtc: null, reasonMessage: "maintenance window");
Console.WriteLine($"After indefinite pause: status={r1.Status} next-run={r1.NextOccurrenceAtUtc?.ToString("O") ?? "(none)"}");

var resumeAt = DateTime.UtcNow.AddHours(2);
Console.WriteLine($"Replacing with timed pause until {resumeAt:O}...");
var r2 = await schedules.PauseAsync(lookup, untilUtc: resumeAt, reasonMessage: "drain window");
Console.WriteLine($"After timed pause: status={r2.Status} paused-until={r2.PausedUntilUtc?.ToString("O") ?? "(none)"}");

Console.WriteLine("Resuming schedule...");

var r3 = await schedules.ResumeAsync(lookup, reasonMessage: "drain complete");
Console.WriteLine($"After resume: status={r3.Status} next-run={r3.NextOccurrenceAtUtc?.ToString("O") ?? "(none)"}");
```

## 4. Resume it

A resume clears the pause and keeps the cursor; the next admission pass decides any missed occurrence.

The lines that matter:

```csharp
var r3 = await schedules.ResumeAsync(lookup, reasonMessage: "drain complete");
```

In `schedule-control.cs` (excerpt):

```csharp
Console.WriteLine("Resuming schedule...");

var r3 = await schedules.ResumeAsync(lookup, reasonMessage: "drain complete");
Console.WriteLine($"After resume: status={r3.Status} next-run={r3.NextOccurrenceAtUtc?.ToString("O") ?? "(none)"}");

// The stored schedule confirms the resume: active again, with a next occurrence.
var schedule = await schedules.GetAsync(lookup);
Console.WriteLine($"Query confirms: status={schedule?.Status} next-run={schedule?.NextOccurrenceAtUtc?.ToString("O") ?? "(none)"}");
```

## 5. The job it acts on

`schedule-control.cs` (excerpt):

```csharp
public sealed class HourlyReportJob
{
    // 1h interval: will not fire during the short demo run, so only schedule-control is exercised.
    [Job("hourly-report", EventRecording = EventRecordingCode.Failures)]
    [Schedule("every-hour", "1h")]
    public async Task Handle(CancellationToken ct)
    {
        await Task.Delay(100, ct);
        Console.WriteLine("hourly report generated");
    }
}
```

## 6. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/100-scheduling/105-schedule-control
```

Its output must contain:

```text
After indefinite pause: status=Paused
After timed pause: status=Paused paused-until=
After resume: status=Active
Query confirms: status=Active
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- When a paused schedule resumes, its `MisfireStrategy` decides what becomes of the occurrences that passed meanwhile, as it does after downtime.
- A job on a schedule runs across every deploy, for as long as the application lives. The name in `[Job("hourly-report")]` and the namespace in `[assembly: JobNamespace("schedule-control")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/100-scheduling/105-schedule-control/schedule-control.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to run a scheduled job now, and see when it runs next](/learn/115-run-schedule-now.md)
