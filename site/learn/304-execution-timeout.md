# How to cut off an attempt that runs too long

`ExecutionTimeout` caps one attempt: when the time is up, the handler's `CancellationToken` trips and the cut spends an attempt.

## 1. Set the timeout on the job

ExecutionTimeout caps a single attempt: after 2s the framework trips the CancellationToken. The cut spends an attempt, and with MaxAttempts = 1 the job ends `Failed`.

The lines that matter:

```csharp
[Job("slow-report", ExecutionTimeout = "2s", MaxAttempts = 1)]
```

In `execution-timeout.cs` (excerpt):

```csharp
public sealed class SlowReportJob
{
    [Job("slow-report", ExecutionTimeout = "2s", MaxAttempts = 1)]
    public async Task Handle(SlowReport input, JobContext ctx, CancellationToken ct)
    {
        Console.WriteLine($"[{input.Name}] generating report (this runs too long)...");
        await Task.Delay(TimeSpan.FromSeconds(10), ct); // exceeds the 2s timeout, so ct trips here
        Console.WriteLine($"[{input.Name}] report done"); // never reached
    }
}
```

## 2. Pass the token to the work, so the timeout can stop it

The lines that matter:

```csharp
await Task.Delay(TimeSpan.FromSeconds(10), ct); // exceeds the 2s timeout, so ct trips here
```

In `execution-timeout.cs` (excerpt):

```csharp
public sealed class SlowReportJob
{
    [Job("slow-report", ExecutionTimeout = "2s", MaxAttempts = 1)]
    public async Task Handle(SlowReport input, JobContext ctx, CancellationToken ct)
    {
        Console.WriteLine($"[{input.Name}] generating report (this runs too long)...");
        await Task.Delay(TimeSpan.FromSeconds(10), ct); // exceeds the 2s timeout, so ct trips here
        Console.WriteLine($"[{input.Name}] report done"); // never reached
    }
}
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/300-failure-and-recovery/304-execution-timeout
```

Its output must contain:

```text
[q3] generating report (this runs too long)...
status=Failed
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- A handler that ignores its token cannot be stopped from outside: it keeps its lease and its locks until it returns. Pass the token to everything the handler awaits.
- The name in `[Job("slow-report")]` and the namespace in `[assembly: JobNamespace("execution-timeout")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `SlowReport` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `slow-report-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/300-failure-and-recovery/304-execution-timeout/execution-timeout.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to stop cleanly when a job is cancelled](/learn/008-cancellation-token.md)
