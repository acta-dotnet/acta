# How to let one job at a time touch a resource

`RunWithLockAsync` holds a named lock around a piece of work, so jobs that name the same lock take turns.

## 1. Run the work under a named lock

Named lock held for the action; same key serializes both concurrently-running jobs. To exclude the whole job instead, set ConcurrencyKey on enqueue (see 209-concurrency-key). `UpdateAsync` is the work that must not overlap.

The lines that matter:

```csharp
await ctx.RunWithLockAsync("inventory", () => UpdateAsync(input.Sku, ct));
```

In `run-with-lock.cs` (excerpt):

```csharp
[Job("update-inventory")]
public async Task Handle(UpdateInventory input, JobContext ctx, CancellationToken ct)
{
    await ctx.RunWithLockAsync("inventory", () => UpdateAsync(input.Sku, ct));
}

private static readonly Lock Gate = new();
private static int _inside;
```

## 2. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/200-durable-execution/207-run-with-lock
```

Its output must contain:

```text
[sku-A] done, releasing lock
[sku-B] done, releasing lock
Most jobs inside the lock at once: 1
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- Acquiring the lock waits about 30 seconds, the `timeout:` argument, before it throws `LockAcquisitionTimeoutException`.
- The hold renews with the holder's heartbeat, so a dead holder keeps the lock for up to one lease.
- A lock cannot stop a write already on its way when the lease ran out. When the action writes to a table of your own, take the lock as its argument, `held => ...`, and check `held.FencingToken` in the `UPDATE`: [A late write to a table of your own](https://github.com/acta-dotnet/acta/blob/main/docs/developer-guide.md#a-late-write-to-a-table-of-your-own).
- The name in `[Job("update-inventory")]` and the namespace in `[assembly: JobNamespace("run-with-lock")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `UpdateInventory` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `update-inventory-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/200-durable-execution/207-run-with-lock/run-with-lock.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to limit how many jobs run at once, and how often they start](/learn/209-concurrency-key.md)
