# How to check again later without spending a retry

`RescheduleAsync` ends the execution and runs the handler again after a delay, without counting as a failure or spending a retry.

## 1. Reschedule when the answer is not there yet

RescheduleAsync re-arms the job after a delay without burning the retry budget; the handler stops here and replays on the next run (RescheduleUntilAsync takes an absolute time).

The lines that matter:

```csharp
Console.WriteLine($"[{input.Url}] not ready, rescheduling...");
await ctx.RescheduleAsync(TimeSpan.FromSeconds(1), "resource not ready");
```

In `reschedule.cs` (excerpt):

```csharp
public sealed class PollResourceJob
{
    private static int _tries;

    [Job("poll-resource")]
    public async Task Handle(PollResource input, JobContext ctx)
    {
        var ready = Interlocked.Increment(ref _tries) >= 2;
        if (!ready)
        {
            Console.WriteLine($"[{input.Url}] not ready, rescheduling...");
            await ctx.RescheduleAsync(TimeSpan.FromSeconds(1), "resource not ready");
        }

        Console.WriteLine($"[{input.Url}] ready - processed");
    }
}
```

## 2. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/300-failure-and-recovery/306-reschedule
```

Its output must contain:

```text
[api.example.com/report] not ready, rescheduling...
[api.example.com/report] ready - processed
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- `RescheduleAsync` ends the attempt by throwing, so a broad `catch` around it swallows the reschedule. Catch narrower, or rethrow `JobControlException`; the build flags the broad catch as `ACTA0151`.
- Between two attempts a job waits in the database under its name. The name in `[Job("poll-resource")]` and the namespace in `[assembly: JobNamespace("reschedule")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `PollResource` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `poll-resource-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/300-failure-and-recovery/306-reschedule/reschedule.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to keep finished work from repeating on a retry](/learn/202-durable-step.md)
