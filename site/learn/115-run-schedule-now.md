# How to run a scheduled job now, and see when it runs next

`jobs.Schedules` answers when a schedule fires next and fires it once, now, without moving its own times.

## 1. See when it fires next

The job, `close-books`, is on the schedule `monthly`, the first of every month at two. `PreviewAsync` works out its next occurrences from now, in UTC, and changes nothing.

The lines that matter:

```csharp
var preview = await jobs.Schedules.PreviewAsync(monthly, count: 3);
```

In `run-schedule-now.cs` (excerpt):

```csharp
var jobs = host.Services.GetRequiredService<IJobs>();

// A schedule is named by its namespace, its job, and its own name.
var monthly = new ScheduleLookup("run-schedule-now", "close-books", "monthly");

var preview = await jobs.Schedules.PreviewAsync(monthly, count: 3);
Console.WriteLine($"It fires next at {string.Join(", ", preview!.NextOccurrencesUtc.Select(at => at.ToString("yyyy-MM-dd HH:mm")))} UTC");

var before = await jobs.Schedules.GetAsync(monthly);
```

## 2. Run it once, now

`TriggerAsync` fires the schedule's job at once and answers which job that is. The reason is stored with the event the trigger writes.

The lines that matter:

```csharp
var fired = await jobs.Schedules.TriggerAsync(monthly, reasonMessage: "books reopened for a late invoice");
```

In `run-schedule-now.cs` (excerpt):

```csharp
var preview = await jobs.Schedules.PreviewAsync(monthly, count: 3);
Console.WriteLine($"It fires next at {string.Join(", ", preview!.NextOccurrencesUtc.Select(at => at.ToString("yyyy-MM-dd HH:mm")))} UTC");

var before = await jobs.Schedules.GetAsync(monthly);

var fired = await jobs.Schedules.TriggerAsync(monthly, reasonMessage: "books reopened for a late invoice");
await books.ClosedOnce.WaitAsync(TimeSpan.FromSeconds(20));
Console.WriteLine($"Triggered: {fired.Action}. The books were closed {books.Closed} time, without waiting for the first of the month.");

var schedule = await jobs.Schedules.GetAsync(monthly);
Console.WriteLine($"Still due when it was before the trigger: {schedule!.NextOccurrenceAtUtc == before!.NextOccurrenceAtUtc}");
```

## 3. Its own times did not move

A trigger is one extra firing. The schedule is still due at the instant it was due at before the trigger.

The lines that matter:

```csharp
var schedule = await jobs.Schedules.GetAsync(monthly);
```

In `run-schedule-now.cs` (excerpt):

```csharp
var before = await jobs.Schedules.GetAsync(monthly);

var fired = await jobs.Schedules.TriggerAsync(monthly, reasonMessage: "books reopened for a late invoice");
await books.ClosedOnce.WaitAsync(TimeSpan.FromSeconds(20));
Console.WriteLine($"Triggered: {fired.Action}. The books were closed {books.Closed} time, without waiting for the first of the month.");

var schedule = await jobs.Schedules.GetAsync(monthly);
Console.WriteLine($"Still due when it was before the trigger: {schedule!.NextOccurrenceAtUtc == before!.NextOccurrenceAtUtc}");

await host.StopAsync();
```

## 4. The job it acts on

`run-schedule-now.cs` (excerpt):

```csharp
public sealed class CloseBooksJob(FakeBooks books)
{
    [Job("close-books")]
    [Schedule("monthly", "0 2 1 * *")]
    public void Handle() => books.Close();
}
```

## 5. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/100-scheduling/115-run-schedule-now
```

Its output must contain:

```text
Triggered: Applied. The books were closed 1 time
Still due when it was before the trigger: True
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- A job on a schedule runs across every deploy, for as long as the application lives. The name in `[Job("close-books")]` and the namespace in `[assembly: JobNamespace("run-schedule-now")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- A trigger is one extra firing. It leaves the schedule's own times untouched, so the next occurrence still fires when it would have.
- A trigger is refused while the schedule is paused, while its namespace is suspended, and while its job is not `Idle`: paused, cancelled, failed, or still running an earlier firing. On a `PerOccurrence` job it is refused while the schedule is at `MaxOutstanding`. Read `Action` on the answer.
- A trigger fires now, not for a past occurrence. The firing carries no period of its own unless the job's input or the application's data gives it one.
- A scheduled job goes back to `Idle` after each firing and never finishes, so `WaitAsync` on the job a trigger answers waits out its whole time limit. A job declared `ScheduledDelivery = PerOccurrence` is a fresh job for each firing, and that one can be waited for.
- `PreviewAsync` answers in UTC, counted from now, and changes nothing.

## Check yourself

1. The monthly schedule is due on the 1st at 02:00. An operator triggers it on the 28th at 23:10. When does the job run?
   - a) On the 28th only: the trigger takes the place of the next occurrence
   - b) On the 28th at 23:10 and again on the 1st at 02:00
   - c) On the 1st only: a trigger waits for the next occurrence
   - Answer: b. A trigger is one extra firing and leaves the schedule's own times untouched.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/100-scheduling/115-run-schedule-now/run-schedule-now.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to run a job for past periods](/learn/116-backfill-past-periods.md)
