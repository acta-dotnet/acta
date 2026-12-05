# How to drop a job that is past its deadline

A `Deadline` is the whole job's budget, measured from its creation. Under the default, strict behaviour an overdue job is cancelled before its handler runs.

## 1. Give the job a deadline

Deadline is the whole-job budget measured from creation, stable across retries (unlike 304's ExecutionTimeout, which caps a single attempt). Strict is the default: an overdue job is cancelled at admission, and a retry that would land past the deadline is refused re-arm. To show an overdue job the program holds the first execution past the deadline: `jobs.ScheduleAsync(new GenerateReport("q3"), TimeSpan.FromSeconds(4))`.

The lines that matter:

```csharp
[Job("generate-report", Deadline = "2s")]
```

In `deadline-strict.cs` (excerpt):

```csharp
public static class GenerateReportJob
{
    [Job("generate-report", Deadline = "2s")]
    public static void Handle(GenerateReport input) =>
        Console.WriteLine($"building the {input.Quarter} report (never printed; the job was overdue before it ran)");
}
```

## 2. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/300-failure-and-recovery/307-deadline-strict
```

Its output must contain:

```text
enqueued; 2s deadline, but the first execution is held 4s.
] status=Cancelled failureCount=0
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- Under a strict deadline a failure whose retry would land past the deadline ends the job. `ctx.IsLastAttempt` answers for the moment it is read, and the completion reads the time left again when it lands, so close to the deadline the answer can change in between.
- The name in `[Job("generate-report")]` and the namespace in `[assembly: JobNamespace("deadline-strict")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `GenerateReport` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `generate-report-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/300-failure-and-recovery/307-deadline-strict/deadline-strict.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to run an overdue job in a reduced mode](/learn/308-deadline-advisory.md)
