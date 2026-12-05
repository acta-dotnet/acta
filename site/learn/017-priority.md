# How to run urgent jobs first

A priority on the enqueue decides which of the jobs that are due at once a worker claims first.

## 1. Set the priority when you enqueue

`Priority` is an option of the enqueue. When several jobs are due at once, the worker claims the one with the higher priority first, whichever arrived first. `together` is one instant a moment ahead that every job here shares, so they all come due at once.

The lines that matter:

```csharp
await jobs.EnqueueAsync(new GenerateReport("URGENT"), o => o.Priority(JobPriorityCode.High).NextRunAt(together));
```

In `priority.cs` (excerpt):

```csharp
await jobs.EnqueueAsync(new GenerateReport("URGENT"), o => o.Priority(JobPriorityCode.High).NextRunAt(together));
Console.WriteLine("Enqueued. Worker is running - press Ctrl+C to stop.");

await host.WaitForShutdownAsync();
await host.StopAsync();
```

## 2. The job it acts on

`priority.cs` (excerpt):

```csharp
public static class ReportJob
{
    [Job("generate-report")]
    public static async Task Handle(GenerateReport input, CancellationToken ct)
    {
        Console.WriteLine($"running {input.Name}");
        await Task.Delay(400, ct);
    }
}
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/000-fundamentals/017-priority
```

Its output must contain:

```text
running URGENT
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- Priority is strict, with no aging: a steady stream of high-priority jobs holds the low-priority ones back. Work that must not wait behind other work belongs in a namespace of its own.
- The name in `[Job("generate-report")]` and the namespace in `[assembly: JobNamespace("priority")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `GenerateReport` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `generate-report-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/000-fundamentals/017-priority/priority.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to label jobs so you can find them](/learn/018-tags.md)
