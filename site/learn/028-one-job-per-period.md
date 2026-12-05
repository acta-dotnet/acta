# How to allow one job per hour or per day

An idempotency key that carries the hour or the day lets one job in for that period: `IdempotencyKey.PerHour` and `IdempotencyKey.PerDay`. A second enqueue inside the period answers the first one's job.

## 1. Make the key from the hour

`PerHour` puts the hour its instant falls in, counted in UTC, into the key, so every enqueue for the same `account` inside that hour composes the same key. The everyday call leaves the instant out and reads the clock: `IdempotencyKey.PerHour("send-summary", account)`. This program names its instants, so it prints the same on any day: the first is ten to eleven.

The lines that matter:

```csharp
var tenTo = new DateTimeOffset(2025, 6, 1, 10, 50, 0, TimeSpan.Zero);
var first = await jobs.EnqueueAsync(new SendSummary(account), o =>
    o.IdempotencyKey(IdempotencyKey.PerHour("send-summary", account, tenTo))
);
```

In `one-job-per-period.cs` (excerpt):

```csharp
var jobs = host.Services.GetRequiredService<IJobs>();

// An account for each run keeps a second run on the same local database from meeting the first run's jobs.
var account = $"acme-{DateTime.UtcNow:yyyyMMddHHmmssfff}";

var tenTo = new DateTimeOffset(2025, 6, 1, 10, 50, 0, TimeSpan.Zero);
var first = await jobs.EnqueueAsync(new SendSummary(account), o =>
    o.IdempotencyKey(IdempotencyKey.PerHour("send-summary", account, tenTo))
);

var fiveTo = tenTo.AddMinutes(5);
var sameHour = await jobs.EnqueueAsync(new SendSummary(account), o =>
    o.IdempotencyKey(IdempotencyKey.PerHour("send-summary", account, fiveTo))
);
Console.WriteLine($"Same hour: {sameHour.Action}, the first job again: {sameHour.JobRef == first.JobRef}");
```

## 2. Enqueue again inside the hour and get the first job back

Five minutes later is the same hour and the same key. Nothing new is stored, and the answer is the first job.

The lines that matter:

```csharp
var fiveTo = tenTo.AddMinutes(5);
var sameHour = await jobs.EnqueueAsync(new SendSummary(account), o =>
    o.IdempotencyKey(IdempotencyKey.PerHour("send-summary", account, fiveTo))
);
```

In `one-job-per-period.cs` (excerpt):

```csharp
var tenTo = new DateTimeOffset(2025, 6, 1, 10, 50, 0, TimeSpan.Zero);
var first = await jobs.EnqueueAsync(new SendSummary(account), o =>
    o.IdempotencyKey(IdempotencyKey.PerHour("send-summary", account, tenTo))
);

var fiveTo = tenTo.AddMinutes(5);
var sameHour = await jobs.EnqueueAsync(new SendSummary(account), o =>
    o.IdempotencyKey(IdempotencyKey.PerHour("send-summary", account, fiveTo))
);
Console.WriteLine($"Same hour: {sameHour.Action}, the first job again: {sameHour.JobRef == first.JobRef}");
```

## 3. Enqueue in the next hour and get a new job

Ten past eleven is fifteen minutes on and another hour, so the key differs and a new job is made.

The lines that matter:

```csharp
var tenPast = tenTo.AddMinutes(20);
var nextHour = await jobs.EnqueueAsync(new SendSummary(account), o =>
    o.IdempotencyKey(IdempotencyKey.PerHour("send-summary", account, tenPast))
);
```

In `one-job-per-period.cs` (excerpt):

```csharp
var fiveTo = tenTo.AddMinutes(5);
var sameHour = await jobs.EnqueueAsync(new SendSummary(account), o =>
    o.IdempotencyKey(IdempotencyKey.PerHour("send-summary", account, fiveTo))
);
Console.WriteLine($"Same hour: {sameHour.Action}, the first job again: {sameHour.JobRef == first.JobRef}");

var tenPast = tenTo.AddMinutes(20);
var nextHour = await jobs.EnqueueAsync(new SendSummary(account), o =>
    o.IdempotencyKey(IdempotencyKey.PerHour("send-summary", account, tenPast))
);
Console.WriteLine($"Next hour: {nextHour.Action}");
```

## 4. Make the key from the day

`PerDay` does the same with the day, and reads today's date in UTC when the day is left out. For any other size, `PerTimeBucket` takes the size itself.

The lines that matter:

```csharp
var sunday = new DateOnly(2025, 6, 1);
var daily = await jobs.EnqueueAsync(new SendSummary(account), o =>
    o.IdempotencyKey(IdempotencyKey.PerDay("send-summary", account, sunday))
);
var sameDay = await jobs.EnqueueAsync(new SendSummary(account), o =>
    o.IdempotencyKey(IdempotencyKey.PerDay("send-summary", account, sunday))
);
var nextDay = await jobs.EnqueueAsync(new SendSummary(account), o =>
    o.IdempotencyKey(IdempotencyKey.PerDay("send-summary", account, sunday.AddDays(1)))
);
```

In `one-job-per-period.cs` (excerpt):

```csharp
var tenPast = tenTo.AddMinutes(20);
var nextHour = await jobs.EnqueueAsync(new SendSummary(account), o =>
    o.IdempotencyKey(IdempotencyKey.PerHour("send-summary", account, tenPast))
);
Console.WriteLine($"Next hour: {nextHour.Action}");

var sunday = new DateOnly(2025, 6, 1);
var daily = await jobs.EnqueueAsync(new SendSummary(account), o =>
    o.IdempotencyKey(IdempotencyKey.PerDay("send-summary", account, sunday))
);
var sameDay = await jobs.EnqueueAsync(new SendSummary(account), o =>
    o.IdempotencyKey(IdempotencyKey.PerDay("send-summary", account, sunday))
);
var nextDay = await jobs.EnqueueAsync(new SendSummary(account), o =>
    o.IdempotencyKey(IdempotencyKey.PerDay("send-summary", account, sunday.AddDays(1)))
);
Console.WriteLine($"Same day: {sameDay.Action}, the first job again: {sameDay.JobRef == daily.JobRef}");
Console.WriteLine($"Next day: {nextDay.Action}");

await host.StopAsync();
```

## 5. The job it acts on

`one-job-per-period.cs` (excerpt):

```csharp
public static class SendSummaryJob
{
    [Job("send-summary")]
    public static void Handle(SendSummary summary) { }
}
```

## 6. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/000-fundamentals/028-one-job-per-period
```

Its output must contain:

```text
Same hour: Deduplicated, the first job again: True
Next hour: Inserted
Same day: Deduplicated, the first job again: True
Next day: Inserted
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The period is part of the key, so it is counted the same way by every caller: in UTC. A day that should end at local midnight takes the `PerDay` overload with a `DateOnly` you work out yourself.
- The key lets one job in per period. It does not spread jobs out: a job at 10:59 and another at 11:00 are both let in. To pace work, see [Keep calls to a partner API under its quota](/learn/226-partner-api-quota.md).
- The second enqueue of a period answers the first job, whatever became of it. A job that failed is not run again by another enqueue in the same period.
- The key carries the job's name, so two jobs can use the same business key for the same hour without meeting.
- A key holds for as long as its job is kept. Retention deletes the job and frees the key.
- The name in `[Job("send-summary")]` and the namespace in `[assembly: JobNamespace("one-job-per-period")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `SendSummary` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `send-summary-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## Check yourself

1. A job is enqueued at 10:59 UTC and again at 11:01 UTC, both under `IdempotencyKey.PerHour`. How many jobs are there?
   - a) One: the two are two minutes apart
   - b) Two: they fall in different hours
   - c) None: the second cancels the first
   - Answer: b. The key carries the hour, not the time since the last job.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/000-fundamentals/028-one-job-per-period/one-job-per-period.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to start work when the app starts](/learn/031-start-work-at-startup.md)
