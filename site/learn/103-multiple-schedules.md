# How to give one job several schedules

Several `[Schedule]` attributes on one job share one permanent job, and schedules that come due together fire it once.

## 1. Put several schedules on the one job

Several [Schedule]s share one permanent job; schedules due at the same instant coalesce into ONE execution, and ctx.TriggeringSchedules reports which fired.

The lines that matter:

```csharp
[Schedule("fast", "PT10S")]
[Schedule("faster", "PT5S")]
```

In `multiple-schedules.cs` (excerpt):

```csharp
public sealed class ReportJob
{
    [Job("report", ScheduledDelivery = ScheduledDelivery.Permanent, EventRecording = EventRecording.Audit)]
    [Schedule("fast", "PT10S")]
    [Schedule("faster", "PT5S")]
    public Task Handle(JobContext ctx)
    {
        Console.WriteLine(
            $"{DateTime.UtcNow:HH:mm:ss} UTC fired by [{string.Join(", ", ctx.TriggeringSchedules.Select(s => s.ScheduleName))}]"
        );
        return Task.CompletedTask;
    }
}
```

## 2. Read which schedules fired this execution

`ctx.TriggeringSchedules` lists the schedules this firing answers: one when a single schedule fell due, several when they fell due together.

The lines that matter:

```csharp
Console.WriteLine(
    $"{DateTime.UtcNow:HH:mm:ss} UTC fired by [{string.Join(", ", ctx.TriggeringSchedules.Select(s => s.ScheduleName))}]"
);
```

In `multiple-schedules.cs` (excerpt):

```csharp
public sealed class ReportJob
{
    [Job("report", ScheduledDelivery = ScheduledDelivery.Permanent, EventRecording = EventRecording.Audit)]
    [Schedule("fast", "PT10S")]
    [Schedule("faster", "PT5S")]
    public Task Handle(JobContext ctx)
    {
        Console.WriteLine(
            $"{DateTime.UtcNow:HH:mm:ss} UTC fired by [{string.Join(", ", ctx.TriggeringSchedules.Select(s => s.ScheduleName))}]"
        );
        return Task.CompletedTask;
    }
}
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/100-scheduling/103-multiple-schedules
```

Its output must contain:

```text
fired by [faster]
fired by [fast, faster]
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- Schedules of one permanent job that fall due together coalesce into one firing, and `ctx.TriggeringSchedules` names each of them with its occurrence.
- A job on a schedule runs across every deploy, for as long as the application lives. The name in `[Job("report")]` and the namespace in `[assembly: JobNamespace("multiple-schedules")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

## The lab behind it: one permanent job, moving cursors

This program is an Engineering Lab: beside the how-to it prints the rows that show what happened, and its notes weigh the design against the alternatives.

### The problem

Row-per-occurrence schedulers make every tick a new durable identity. That preserves independent
history, but it also creates unbounded job rows and more duplicate-fire edges.

### Common approaches

- Insert one job for every occurrence.
- Keep one permanent job and advance schedule cursors.
- Let an external scheduler enqueue one-shot work.
- Use an in-process timer and accept process-local availability.

### Why this design

Acta stores one reusable job identity and one cursor per schedule. A due schedule admits a firing onto the
same permanent job; schedules due together coalesce into one firing, whose `TriggeringSchedules` names what fired.

### Trade-offs

Occurrence history lives in the job's events rather than in a new job identity, as far as `EventRecording`
keeps it; the job itself stores only its latest successful occurrence's result. Each schedule
still needs its own cursor, and coalescing is intentionally not a record of every missed business event.

### Run the experiment

```bash
dotnet run --project learn/100-scheduling/103-multiple-schedules
```

The twelve-second run lets the five- and ten-second cursors move before printing the proof.

### Rows to inspect

Run with `--all-columns` to execute the visible `SELECT *` Explore query first. The default Notice
queries select the fields that prove the lesson, and the text below explains their meaning.

Expect one `jobs_view` row, two `schedules_view` rows, and several `events_view` executions. The view
queries are operator/learning surfaces; code should normally use `IJobs` and
`IJobs.Schedules`.

### Break it

Stop the process for more than a minute, restart it, and inspect how the misfire policy advances the
cursors (this lab declares none, so the default `Skip` applies; a cursor less than a minute overdue at a
start still fires). Lab [`106-schedule-misfire`](/learn/106-schedule-misfire.md) isolates the `Skip` versus
`CatchUpOnce` decision.

### When not to use

Use one-shot jobs when each financial/accounting occurrence needs an independent identity, retention
period, idempotency key, or audit outcome. Use an external scheduler when scheduling authority must sit
outside the Acta database.

### Source trail

- [The related Engineering Lab](https://github.com/acta-dotnet/acta/blob/main/docs/engineering-labs.md)
- [`multiple-schedules.cs`](https://github.com/acta-dotnet/acta/blob/main/learn/100-scheduling/103-multiple-schedules/multiple-schedules.cs)
- [`ScheduleAdmitter.cs`](https://github.com/acta-dotnet/acta/blob/main/src/Acta/Engine/Scheduling/ScheduleAdmitter.cs)
- [`SchedulesView.sqlite.sql`](https://github.com/acta-dotnet/acta/blob/main/src/Acta/Schema/Views/SchedulesView.sqlite.sql)

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/100-scheduling/103-multiple-schedules/multiple-schedules.cs)

Verified with every Acta release

`UseLocalDatabase` and `LearnLab` are helpers of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to decide what happens to runs a schedule missed](/learn/106-schedule-misfire.md)
