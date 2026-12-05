# How to fail a job for good, with no retry

`FailAsync` ends the job as `Failed` at once, whatever its retry budget. A thrown exception would be retried.

## 1. End the job as failed where retrying cannot help

FailAsync ends the job as Failed now (no retry); a thrown exception retries to MaxAttempts.

The lines that matter:

```csharp
await ctx.FailAsync("file is corrupt and cannot be processed");
```

In `fail-job.cs` (excerpt):

```csharp
public sealed class ProcessUploadJob
{
    // FailAsync is terminal even with MaxAttempts = 5: it ends the job, it does not retry.
    [Job("process-upload", MaxAttempts = 5)]
    public async Task Handle(ProcessUpload upload, JobContext ctx)
    {
        if (upload.Corrupt)
        {
            await ctx.FailAsync("file is corrupt and cannot be processed");
        }

        Console.WriteLine($"[{upload.FileName}] file processed");
    }
}
```

## 2. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/300-failure-and-recovery/301-fail-job
```

Its output must contain:

```text
status=Failed, failureCount=0
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- `FailAsync` ends the job by throwing, so nothing after it runs. The compiler cannot see that: in a handler that returns a value, write `return` or `throw` after it.
- A job ended this way reads `Failed` with `FailureCount` 0: no attempt failed, the handler ended it.
- A thrown exception is retried unless it is one Acta never retries, such as `NotSupportedException`, or the application declared its type final with `j.DoNotRetry<TException>()` in `UseActa`. `FailAsync` ends this one job; `DoNotRetry` applies to every job that throws the type.
- The name in `[Job("process-upload")]` and the namespace in `[assembly: JobNamespace("fail-job")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `ProcessUpload` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `process-upload-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/300-failure-and-recovery/301-fail-job/fail-job.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to deliver a webhook: retry while the receiver is down, stop when it refuses](/learn/313-webhook-delivery.md)
