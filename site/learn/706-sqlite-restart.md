# How to restart a crashed app on SQLite and get its work back

On SQLite a starting worker releases the work of processes on the same machine that have ended, so a restarted app takes a lost job back at once. Nothing has to be written for it; the crash spends one attempt.

## 1. Give the job a retry budget, because a crash spends an attempt

The attempt a dead process held is taken back as a failed one. With one attempt only, the crash would end the job instead of handing it to the restarted app.

The lines that matter:

```csharp
[Job("export", MaxAttempts = 3)]
```

In `sqlite-restart.cs` (excerpt):

```csharp
public sealed class ExportJob(AppRun run)
{
    [Job("export", MaxAttempts = 3)]
    public async Task Handle(Export input, JobContext ctx, CancellationToken ct)
    {
        Console.WriteLine($"[{run.Name}] export of {input.What} started, execution {ctx.ExecutionNumber}");
        if (run.First)
        {
            Console.Out.Flush();
            Process.GetCurrentProcess().Kill();
        }

        await Task.Delay(300, ct);
        Console.WriteLine($"[{run.Name}] export of {input.What} finished");
    }
}
```

## 2. Start the app again

There is no recovery call to make. A worker that starts on SQLite releases the work of processes on the same machine that have ended, so the export the dead process held is due at once and this process runs it. The program started a copy of itself first, `first-run`, which enqueued the export under an idempotency key and was killed in the middle of it; this is the second start.

The lines that matter:

```csharp
using var host = builder.Build();
await host.StartAsync();
```

In `sqlite-restart.cs` (excerpt):

```csharp
using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();
```

## 3. Read that the same job finished

The job the first run enqueued is found by its key. It is one job with two executions: the one that was lost and the one that finished.

The lines that matter:

```csharp
var export = JobLookup.ByIdempotencyKey("sqlite-restart", exportKey);
(await jobs.WaitAsync(export)).ThrowIfFailed();
var job = (await jobs.GetAsync(export))!;
var why = (await jobs.ExplainAsync(export))!;
Console.WriteLine($"final status: {job.Status.Code}, executions: {job.ExecutionNumber}");
Console.WriteLine(why.Headline);
```

In `sqlite-restart.cs` (excerpt):

```csharp
var export = JobLookup.ByIdempotencyKey("sqlite-restart", exportKey);
(await jobs.WaitAsync(export)).ThrowIfFailed();
var job = (await jobs.GetAsync(export))!;
var why = (await jobs.ExplainAsync(export))!;
Console.WriteLine($"final status: {job.Status.Code}, executions: {job.ExecutionNumber}");
Console.WriteLine(why.Headline);

await host.StopAsync();
```

## 4. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/700-topology-and-deployment/706-sqlite-restart
```

Its output must contain:

```text
[first run] export of orders started, execution 1
[restarted] export of orders started, execution 2
final status: succeeded, executions: 2
Succeeded after 1 lost lease.
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- On SQLite a restart brings a lost attempt back at once: a starting worker releases the work of processes on the same machine that have ended. A server database waits out the lease instead, as in [recover the work of a killed worker](/learn/705-worker-crash-recovery.md).
- A crash counts against the retry budget, and the job it took back is due again at once, without the backoff.
- The handler runs again from its first line. Work that finished before the crash and must not repeat belongs in a step.
- The lost attempt shows as `job.execution-orphaned` on the job's timeline, and Explain counts it as a lost lease.
- A job that is waiting or sleeping holds no lease and needs no recovery.
- The name in `[Job("export")]` and the namespace in `[assembly: JobNamespace("sqlite-restart")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `Export` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `export-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## Check yourself

1. The app is killed while one of its jobs waits for a signal. What does the restarted app have to recover for that job?
   - a) The job, once its lease has run out
   - b) Nothing
   - c) The signal, which has to be raised again
   - Answer: b. A waiting job is a row with no worker and no lease, so the kill took nothing from it. It carries on when its signal is raised, whichever process is running then.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/700-topology-and-deployment/706-sqlite-restart/sqlite-restart.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to recover the work of a killed worker](/learn/705-worker-crash-recovery.md)
