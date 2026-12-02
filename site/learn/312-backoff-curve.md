# How to set how long a job waits between retries

`Backoff` on the job sets how the wait between retries grows: `1s..8s x2 exact` starts at one second, doubles with each failure, and stops growing at eight.

## 1. Write the backoff on the job

Exponential backoff: delays double per failure (1s, 2s, 4s) up to MaxAttempts=4. exact makes the curve deterministic so NextRunAtUtc gaps are observable.

The lines that matter:

```csharp
[Job("flaky-transfer", MaxAttempts = 4, Backoff = "1s..8s x2 exact")]
```

In `backoff-curve.cs` (excerpt):

```csharp
public static class FlakyTransferJob
{
    [Job("flaky-transfer", MaxAttempts = 4, Backoff = "1s..8s x2 exact")]
    public static Task Handle(FlakyTransfer input) =>
        throw new InvalidOperationException($"Transfer {input.Id} failed: upstream unavailable.");
}
```

## 2. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/300-failure-and-recovery/312-backoff-curve
```

Its output must contain:

```text
failure #3: next retry at
job ended: status=Failed failureCount=4
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- With no `Backoff`, retries back off from a minute to a day over 15 attempts, about 4.4 days in all.
- Between two attempts a job waits in the database under its name. The name in `[Job("flaky-transfer")]` and the namespace in `[assembly: JobNamespace("backoff-curve")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `FlakyTransfer` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `flaky-transfer-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/300-failure-and-recovery/312-backoff-curve/backoff-curve.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to fail a job for good, with no retry](/learn/301-fail-job.md)
