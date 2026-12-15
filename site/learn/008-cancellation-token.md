# How to stop cleanly when a job is cancelled

A handler takes a `CancellationToken` and passes it to everything it awaits, so a cancel, a timeout, or a shutdown that outlasts the host's grace period ends it promptly.

## 1. Check the token between pieces of work, and pass it to what you await

The token trips on a cancel from outside, at the `ExecutionTimeout`, on a lost lease, and on a shutdown once the host's `ShutdownTimeout` has passed. A handler that ignores it keeps running after the worker has been told to stop.

The lines that matter:

```csharp
ct.ThrowIfCancellationRequested();
await Task.Delay(100, ct);
```

In `cancellation-token.cs` (excerpt):

```csharp
ct.ThrowIfCancellationRequested();
await Task.Delay(100, ct);
imported = batch;
progress.BatchDone();
```

## 2. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/000-fundamentals/008-cancellation-token
```

Its output must contain:

```text
its token was cancelled
The job ended Cancelled
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The token belongs to one attempt. It is cancelled by a cancel from outside, by the execution timeout, by a worker that is shutting down, and when the worker has lost its lease on the job.
- What comes next depends on the cause, and Acta decides it: a cancel ends the job as Cancelled, an execution timeout retries the job or fails it as its retry settings say, and a shutdown or a lost lease leaves the job for another attempt.
- A cancel from outside ends the job at once. The worker that runs it cancels the token at its next heartbeat, 45 seconds apart unless `Advanced.HeartbeatInterval` says otherwise; this program sets one second so its run is short.
- Nothing stops a handler that ignores its token: it runs on until it returns. Past its execution timeout it keeps its lease and its locks until then.
- No call on `ctx` takes a token: each is cancelled with the attempt.
- The name in `[Job("slow-import")]` and the namespace in `[assembly: JobNamespace("cancellation-token")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `SlowImport` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `slow-import-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/000-fundamentals/008-cancellation-token/cancellation-token.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to drop a job that is past its deadline](/learn/307-deadline-strict.md)
