# How to start each firing of a recurring job clean

A permanent job keeps its variables and step results from one firing to the next. `ResetStateAsync` as the firing's last line clears them, so the next one starts blank.

## 1. Clear the job's durable state as the last act of the firing

Clear the firing's durable state as its last line, so the next firing starts blank. Never at the top: a reset there also runs on every retry and replay of the same firing and erases its progress.

`reset-state.cs` (excerpt):

```csharp
await context.ResetStateAsync(ct);
```

## 2. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/200-durable-execution/214-reset-state
```

Its output must contain:

```text
cycle start - 0 readings carried over (0 means last cycle reset)
cycle done  - 3 readings, avg
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- `"reading-count"` is the key to the stored count. A renamed variable reads as absent.
- The name in `[Job("collect-metrics")]` and the namespace in `Run<ResetStateJobs>("reset-state")` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/200-durable-execution/214-reset-state/reset-state.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to keep another system in sync with a permanent job](/learn/109-continuous-synchronization.md)
