# How to decide what happens to runs a schedule missed

Missed occurrences are a business decision, and `MisfireStrategy` on the schedule makes it. Three schedules miss the same stretch while paused: `Skip`, the default, passes over them and fires only a latest one less than a minute overdue, `CatchUpOnce` runs one firing that covers them all, and `CatchUpAll` runs every one in order.

## 1. Choose the misfire strategy on the schedule

`MisfireStrategy` says what the next admission pass does with the occurrences that came due while the schedule could not fire.

The lines that matter:

```csharp
[Job("skip-report", ScheduledDelivery = ScheduledDelivery.Permanent, EventRecording = EventRecording.Audit)]
[Schedule("every-second", "PT1S", MisfireStrategy = MisfireStrategy.Skip)]
public Task Skip(JobContext ctx, CancellationToken ct) => Run(ctx, ct);

[Job("catch-up-once-report", ScheduledDelivery = ScheduledDelivery.Permanent, EventRecording = EventRecording.Audit)]
[Schedule("every-second", "PT1S", MisfireStrategy = MisfireStrategy.CatchUpOnce)]
public Task CatchUpOnce(JobContext ctx, CancellationToken ct) => Run(ctx, ct);

[Job("catch-up-all-report", ScheduledDelivery = ScheduledDelivery.Permanent, EventRecording = EventRecording.Audit)]
[Schedule("every-second", "PT1S", MisfireStrategy = MisfireStrategy.CatchUpAll)]
public Task CatchUpAll(JobContext ctx, CancellationToken ct) => Run(ctx, ct);
```

In `schedule-misfire.cs` (excerpt):

```csharp
public sealed class MisfireJobs
{
    [Job("skip-report", ScheduledDelivery = ScheduledDelivery.Permanent, EventRecording = EventRecording.Audit)]
    [Schedule("every-second", "PT1S", MisfireStrategy = MisfireStrategy.Skip)]
    public Task Skip(JobContext ctx, CancellationToken ct) => Run(ctx, ct);

    [Job("catch-up-once-report", ScheduledDelivery = ScheduledDelivery.Permanent, EventRecording = EventRecording.Audit)]
    [Schedule("every-second", "PT1S", MisfireStrategy = MisfireStrategy.CatchUpOnce)]
    public Task CatchUpOnce(JobContext ctx, CancellationToken ct) => Run(ctx, ct);

    [Job("catch-up-all-report", ScheduledDelivery = ScheduledDelivery.Permanent, EventRecording = EventRecording.Audit)]
    [Schedule("every-second", "PT1S", MisfireStrategy = MisfireStrategy.CatchUpAll)]
    public Task CatchUpAll(JobContext ctx, CancellationToken ct) => Run(ctx, ct);

    private static async Task Run(JobContext ctx, CancellationToken ct)
    {
        Firings.Record(ctx);
        await Task.Delay(50, ct);
    }
}
```

## 2. Read which occurrences a firing stands for

A catch-up firing can cover a stretch: each triggering schedule gives its occurrence and the instant it covers through.

The lines that matter:

```csharp
foreach (var schedule in ctx.TriggeringSchedules)
{
    Seen.Enqueue((ctx.JobName, schedule.OccurrenceAtUtc, schedule.CoveredThroughUtc));
}
```

In `schedule-misfire.cs` (excerpt):

```csharp
/// <summary>The occurrences each job's firings stood for, as the handler read them from its context.</summary>
public static class Firings
{
    private static readonly ConcurrentQueue<(string Job, DateTime Occurrence, DateTime CoveredThrough)> Seen = new();

    public static void Record(JobContext ctx)
    {
        foreach (var schedule in ctx.TriggeringSchedules)
        {
            Seen.Enqueue((ctx.JobName, schedule.OccurrenceAtUtc, schedule.CoveredThroughUtc));
        }
    }

    public static void Clear() => Seen.Clear();

    /// <summary>The job's firings for occurrences at or before <paramref name="through"/>, in the order they ran.</summary>
    public static IReadOnlyList<(DateTime Occurrence, DateTime CoveredThrough)> Of(string job, DateTime through) =>
        Seen.Where(f => f.Job == job && f.Occurrence <= through).Select(f => (f.Occurrence, f.CoveredThrough)).ToList();
}
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/100-scheduling/106-schedule-misfire
```

Its output must contain:

```text
cursor kept: True
of them (at most the latest); the rest were skipped
catch-up-once-report   ran 1 firing, covering
one per missed occurrence, in order: True
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- `Skip`, the default, passes over missed occurrences, except the latest when it is less than a minute late. `CatchUpOnce` and `CatchUpLatest` make one firing of them, and `CatchUpAll` fires each in order.
- A job on a schedule runs across every deploy, for as long as the application lives. The names in `[Job("skip-report")]`, `[Job("catch-up-once-report")]` and `[Job("catch-up-all-report")]` are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

## The lab behind it: a missed schedule is a business decision

This program is an Engineering Lab: beside the how-to it prints the rows that show what happened, and its notes weigh the design against the alternatives.

### The problem

After downtime or a pause, a schedule cursor points into the past. "Run everything missed," "run once now,"
and "skip ahead" have different business meanings and operational costs.

### Common approaches

- Skip missed instants and move to the next future occurrence.
- Catch up once, coalescing the outage into one recovery execution.
- Run every missed occurrence, in order, as its own execution.
- Materialize every occurrence as independently tracked work.

### Why this design

Each schedule names its policy, and `Skip` is the default when it names none. A resume, like a deploy
or a worker start, decides nothing: it keeps the cursor where it was, and the next admission pass applies the policy
to the occurrences it finds already past. An occurrence less than a minute late still counts as on time.

- `Skip` skips the missed occurrences, except the latest when it is within that minute.
- `CatchUpOnce` runs one firing whose occurrence is the earliest missed and whose covered-through is the
  latest, so the handler knows the stretch it stands for.
- `CatchUpLatest` runs the latest however late it is and skips the earlier ones.
- `CatchUpAll` runs every missed occurrence in order, one firing per settlement.

`[Schedule(ExpireAfter = "1h", ExpireAction = ...)]` bounds how old an occurrence may be before any of these
apply: older ones are skipped with the reason `expired`, and `Pause` also pauses the schedule.

### Trade-offs

`Skip` loses missed work. `CatchUpOnce` keeps the stretch but not one execution per occurrence.
`CatchUpAll` keeps every occurrence but runs them one after another on one permanent job, so a long outage
becomes a long backlog; with `ScheduledDelivery = PerOccurrence` each one is a root job of its own.

### Run the experiment

```bash
dotnet run --project learn/100-scheduling/106-schedule-misfire
```

The program pauses three schedules that fire every second, lets about three occurrences pass, resumes
them, and waits until each policy has decided the stretch. It prints how many firings each ran for the
missed occurrences: `skip-report` at most one, `catch-up-once-report` one covering the stretch, and
`catch-up-all-report` one per missed occurrence, in order.

### Rows to inspect

Run with `--all-columns` to execute the visible `SELECT *` Explore query first. The default Notice
queries select the fields that prove the lesson, and the text below explains their meaning.

`schedules_view` shows the three cursors in the past while the schedules are paused. After the resume,
`events_view` shows each policy's first decision: a `schedule.skipped` range for `skip-report` beside its
admission of the latest, one `schedule.admitted` for `catch-up-once-report` whose details carry the
covered-through instant, and the first of `catch-up-all-report`'s admissions.

### Break it

Pause these one-second schedules for as long as you like: `Skip` still runs the latest occurrence, since
one fell due less than a second before the resume and the grace is a minute. Give a schedule occurrences
more than a minute apart and resume it more than a minute after the one it missed, and `Skip` runs none of
them, while `CatchUpLatest` would still run that latest one.

### When not to use

Use `Skip` for cache refresh, telemetry, and cleanup. Use `CatchUpOnce` for reconciliation or summary work
where one recovery pass matters. Use `CatchUpAll`, or a per-occurrence definition, for accounting or
financial occurrences that must never coalesce.

### Source trail

- [The related Engineering Lab](https://github.com/acta-dotnet/acta/blob/main/docs/engineering-labs.md)
- [`schedule-misfire.cs`](https://github.com/acta-dotnet/acta/blob/main/learn/100-scheduling/106-schedule-misfire/schedule-misfire.cs)
- [`ScheduleEvaluator.cs`](https://github.com/acta-dotnet/acta/blob/main/src/Acta/Domain/Schedules/ScheduleEvaluator.cs)

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/100-scheduling/106-schedule-misfire/schedule-misfire.cs)

Verified with every Acta release

`UseLocalDatabase` and `LearnLab` are helpers of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to pause and resume a schedule](/learn/105-schedule-control.md)
