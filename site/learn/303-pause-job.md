# How to pause a job from inside its handler

`PauseAsync` in a handler parks the job as `Paused` until someone resumes it.

## 1. Pause the job from its handler

`PauseAsync` ends the attempt where it stands and parks the job as `Paused` until someone resumes it. The lines after it run only after the resume, when the handler starts again from its first line.

The lines that matter:

```csharp
if (migration.NeedsApproval)
{
    await ctx.PauseAsync("waiting for operator approval");
    return;
}
```

In `pause-job.cs` (excerpt):

```csharp
public sealed class ApplyMigrationJob
{
    [Job("apply-migration")]
    public async Task Handle(ApplyMigration migration, JobContext ctx)
    {
        if (migration.NeedsApproval)
        {
            await ctx.PauseAsync("waiting for operator approval");
            return;
        }

        Console.WriteLine($"[{migration.Version}] migration applied");
    }
}
```

## 2. Record the approval in the input, then resume

Resume replays the handler from the top with the job's current input, so a plain resume would park the job again. The operator records the approval first: `IJobs.UpdateInputAsync` works on a Paused job, and the resume then reads the updated input. `outcome` is the handle the enqueue answered. A signal (`WaitSignalAsync`, `RaiseSignalAsync`) is the other shape of a gate a person opens.

The lines that matter:

```csharp
await jobs.UpdateInputAsync(outcome, JobPayload.Json(new ApplyMigration("v042", NeedsApproval: false)), "approved by ops");
await jobs.ResumeAsync(outcome, "approved");
```

In `pause-job.cs` (excerpt):

```csharp
var snapshot = await jobs.GetAsync(outcome);
Console.WriteLine($"status={snapshot!.Status}");
Console.WriteLine("The job is parked. Resuming it as-is would replay the handler and park it again, so the");
Console.WriteLine("operator records the approval in the input first, then resumes.");

await jobs.UpdateInputAsync(outcome, JobPayload.Json(new ApplyMigration("v042", NeedsApproval: false)), "approved by ops");
await jobs.ResumeAsync(outcome, "approved");
await Task.Delay(500);
Console.WriteLine($"status={(await jobs.GetAsync(outcome))!.Status}");

await host.StopAsync();
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/300-failure-and-recovery/303-pause-job
```

Its output must contain:

```text
status=Paused
[v042] migration applied
status=Succeeded
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- `ctx.PauseAsync` ends the attempt by throwing, as a wait or a sleep does. A `catch` around it catches narrower or rethrows `JobControlException`; the build flags one that does neither as `ACTA0151`.
- An operator can pause, resume or restart a job long after it was enqueued, and the job asks for its handler by name. The name in `[Job("apply-migration")]` and the namespace in `[assembly: JobNamespace("pause-job")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `ApplyMigration` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `apply-migration-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/300-failure-and-recovery/303-pause-job/pause-job.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to cut off an attempt that runs too long](/learn/304-execution-timeout.md)
