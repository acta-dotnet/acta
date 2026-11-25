# How to keep a value across retries

A durable variable stores a value with the job the first time it is computed, and every later attempt reads the same value.

## 1. Compute the value once and read it back on every attempt

Pin the sync window once: GetOrSet stores it on the first pass and replays it on the retry, so the window can't shift between attempts.

The lines that matter:

```csharp
var syncedAt = await context.GetOrSetVariableAsync("synced-at-utc", () => DateTime.UtcNow, ct);
```

In `durable-variable.cs` (excerpt):

```csharp
public sealed class SyncUsersJob
{
    private static int _attempts;

    [Job("sync-users", MaxAttempts = 2, Backoff = "2s")]
    public async Task Handle(SyncUsers input, JobContext context, CancellationToken ct)
    {
        var syncedAt = await context.GetOrSetVariableAsync("synced-at-utc", () => DateTime.UtcNow, ct);
        Console.WriteLine($"[{input.Source}] syncing changes as of {syncedAt:HH:mm:ss.fff} UTC");

        // Fail the first attempt; the same timestamp comes back on the retry.
        if (Interlocked.Increment(ref _attempts) == 1)
        {
            Console.WriteLine($"[{input.Source}] transient failure - retrying...");
            throw new InvalidOperationException("simulated transient failure");
        }

        Console.WriteLine($"[{input.Source}] sync complete (window pinned at {syncedAt:HH:mm:ss.fff} UTC)");
    }
}
```

## 2. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/200-durable-execution/203-durable-variable
```

Its output must contain:

```text
[crm] transient failure - retrying...
[crm] sync complete (window pinned at
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- `"synced-at-utc"` is the key to the stored value. A renamed variable reads as absent: a retry would not find what the earlier attempt saved.
- The name in `[Job("sync-users")]` and the namespace in `Run<DurableVariableJobs>("durable-variable")` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `SyncUsers` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `sync-users-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/200-durable-execution/203-durable-variable/durable-variable.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to check again later without spending a retry](/learn/306-reschedule.md)
