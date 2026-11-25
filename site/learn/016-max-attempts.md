# How to limit how many times a job retries

`MaxAttempts` on the job is its retry budget. When the last attempt fails, the job ends as `Failed`.

## 1. Set the retry budget on the job

MaxAttempts caps attempts, the first included; "0s" skips backoff. After the last attempt the job ends Failed.

The lines that matter:

```csharp
[Job("flaky-work", MaxAttempts = 3, Backoff = "0s")]
public static Task Handle(FlakyWork input) => throw new InvalidOperationException($"Could not process {input.Item}.");
```

In `max-attempts.cs` (excerpt):

```csharp
public static class FlakyWorkJob
{
    [Job("flaky-work", MaxAttempts = 3, Backoff = "0s")]
    public static Task Handle(FlakyWork input) => throw new InvalidOperationException($"Could not process {input.Item}.");
}
```

## 2. Read how the job ended

The handler always throws; Acta makes up to MaxAttempts attempts, then transitions the job to Failed. The program sleeps long enough for its three instant attempts; an application waits for the end with `await handle.WaitAsync()`.

The lines that matter:

```csharp
var outcome = await jobs.EnqueueAsync(new FlakyWork("widget"));
await Task.Delay(1500);
var snapshot = await jobs.GetAsync(outcome);
Console.WriteLine($"status={snapshot!.Status} failureCount={snapshot.FailureCount}");
```

In `max-attempts.cs` (excerpt):

```csharp
var builder = Host.CreateApplicationBuilder(args);

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.Run<MaxAttemptsJobs>("max-attempts");
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

var outcome = await jobs.EnqueueAsync(new FlakyWork("widget"));
await Task.Delay(1500);
var snapshot = await jobs.GetAsync(outcome);
Console.WriteLine($"status={snapshot!.Status} failureCount={snapshot.FailureCount}");

await host.StopAsync();
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/000-fundamentals/016-max-attempts
```

Its output must contain:

```text
status=Failed failureCount=3
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- `FailureCount` counts the attempts that failed since the job last succeeded, a crash included. It reads 0 again when the job succeeds; the events keep every failure.
- A crash spends an attempt: the attempt a dead worker held is reclaimed as a failed one.
- With no `MaxAttempts`, a job gets 15 attempts, backing off from a minute to a day.
- Between two attempts a job waits in the database under its name. The name in `[Job("flaky-work")]` and the namespace in `Run<MaxAttemptsJobs>("max-attempts")` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `FlakyWork` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `flaky-work-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/000-fundamentals/016-max-attempts/max-attempts.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to set how long a job waits between retries](/learn/312-backoff-curve.md)
