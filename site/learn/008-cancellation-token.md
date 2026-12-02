# How to stop cleanly when a job is cancelled

A handler takes a `CancellationToken` and passes it to everything it awaits, so a cancel, a timeout, or a shutdown that outlasts the host's grace period ends it promptly.

## 1. Check the token between pieces of work, and pass it to what you await

The token trips on an operator's cancel, at the `ExecutionTimeout`, on a lost lease, and on a shutdown once the host's `ShutdownTimeout` has passed. A handler that ignores it keeps running after the worker has been told to stop.

The lines that matter:

```csharp
ct.ThrowIfCancellationRequested();
await Task.Delay(100, ct);
```

In `cancellation-token.cs` (excerpt):

```csharp
public static class ImportJob
{
    // Acta trips the CancellationToken on shutdown or lease loss; the handler must observe it.
    [Job("slow-import")]
    public static async Task Handle(SlowImport input, CancellationToken ct)
    {
        for (var batch = 1; batch <= input.Batches; batch++)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(100, ct);
            Console.WriteLine($"Imported batch {batch}/{input.Batches}");
        }
    }
}
```

## 2. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/000-fundamentals/008-cancellation-token
```

Its output must contain:

```text
Imported batch 3/3
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The name in `[Job("slow-import")]` and the namespace in `[assembly: JobNamespace("cancellation-token")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `SlowImport` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `slow-import-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/000-fundamentals/008-cancellation-token/cancellation-token.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to drop a job that is past its deadline](/learn/307-deadline-strict.md)
