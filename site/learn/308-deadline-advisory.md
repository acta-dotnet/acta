# How to run an overdue job in a reduced mode

With `DeadlineBehavior = Advisory` an overdue job still runs. The handler reads `IsOverdue` and chooses a reduced path.

## 1. Make the deadline advisory

Advisory makes the deadline informational: unlike Strict (307), the engine never cancels an overdue job. The handler reads context.IsOverdue (and context.TimeUntilDeadline) and degrades on its own; here it emits a quick summary instead of the expensive full report when it is late. To show an overdue job the program holds the first run past the deadline, as 307 does.

The lines that matter:

```csharp
[Job("generate-report", Deadline = "2s", DeadlineBehavior = DeadlineBehaviorCode.Advisory)]
```

In `deadline-advisory.cs` (excerpt):

```csharp
public static class GenerateReportJob
{
    [Job("generate-report", Deadline = "2s", DeadlineBehavior = DeadlineBehaviorCode.Advisory)]
    public static async Task Handle(GenerateReport input, JobContext context, CancellationToken ct)
    {
        if (context.IsOverdue)
        {
            Console.WriteLine(
                $"[{context.JobRef}] running late by {context.TimeUntilDeadline}; emitting a quick {input.Quarter} summary."
            );
            return;
        }

        Console.WriteLine($"[{context.JobRef}] on time; building the full {input.Quarter} report...");
        await Task.Delay(TimeSpan.FromSeconds(1), ct);
        Console.WriteLine($"[{context.JobRef}] {input.Quarter} report done.");
    }
}
```

## 2. Ask whether the job is overdue, and do less when it is

The lines that matter:

```csharp
if (context.IsOverdue)
{
    Console.WriteLine(
        $"[{context.JobRef}] running late by {context.TimeUntilDeadline}; emitting a quick {input.Quarter} summary."
    );
    return;
}
```

In `deadline-advisory.cs` (excerpt):

```csharp
public static class GenerateReportJob
{
    [Job("generate-report", Deadline = "2s", DeadlineBehavior = DeadlineBehaviorCode.Advisory)]
    public static async Task Handle(GenerateReport input, JobContext context, CancellationToken ct)
    {
        if (context.IsOverdue)
        {
            Console.WriteLine(
                $"[{context.JobRef}] running late by {context.TimeUntilDeadline}; emitting a quick {input.Quarter} summary."
            );
            return;
        }

        Console.WriteLine($"[{context.JobRef}] on time; building the full {input.Quarter} report...");
        await Task.Delay(TimeSpan.FromSeconds(1), ct);
        Console.WriteLine($"[{context.JobRef}] {input.Quarter} report done.");
    }
}
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/300-failure-and-recovery/308-deadline-advisory
```

Its output must contain:

```text
emitting a quick q3 summary.
] status=Succeeded
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The name in `[Job("generate-report")]` and the namespace in `Run<DeadlineAdvisoryJobs>("deadline-advisory")` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `GenerateReport` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `generate-report-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/300-failure-and-recovery/308-deadline-advisory/deadline-advisory.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to let one job at a time touch a resource](/learn/207-run-with-lock.md)
