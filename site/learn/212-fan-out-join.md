# How to fan out over a list and merge the results

`MapAsync` starts one child job per item of a list, waits for them all, and hands back each item's result for the parent to merge.

## 1. Map the list onto child jobs

MapAsync starts one child per chunk and waits for all of them. Each child is keyed by its range, so a replay finds the same children by name. A child given as its generated call types the map, so each item's outcome carries the child's result and the merge reads no child by id.

The lines that matter:

```csharp
var chunks = await context.MapAsync(
    "chunk",
    request.Chunks,
    itemKey: chunk => $"{chunk.From}-{chunk.To}",
    child: chunk => FanOutJoinJobs.SumRange(chunk),
    ct
);
```

In `fan-out-join.cs` (excerpt):

```csharp
[Job("add-numbers")]
public async Task<SumResult> Handle(AddNumbers request, JobContext context, CancellationToken ct)
{
    var chunks = await context.MapAsync(
        "chunk",
        request.Chunks,
        itemKey: chunk => $"{chunk.From}-{chunk.To}",
        child: chunk => FanOutJoinJobs.SumRange(chunk),
        ct
    );

    if (!chunks.Succeeded)
    {
        await context.FailAsync("a chunk failed", ct);
    }

    return new SumResult(chunks.Items.Sum(item => item.Outcome.ValueOrThrow().Value));
}
```

## 2. Stop if a child failed, then merge the results

The map does not throw for a failed child; the parent asks, and decides. `FailAsync` ends the handler there, so the merge runs only when every chunk succeeded.

The lines that matter:

```csharp
if (!chunks.Succeeded)
{
    await context.FailAsync("a chunk failed", ct);
}

return new SumResult(chunks.Items.Sum(item => item.Outcome.ValueOrThrow().Value));
```

In `fan-out-join.cs` (excerpt):

```csharp
[Job("add-numbers")]
public async Task<SumResult> Handle(AddNumbers request, JobContext context, CancellationToken ct)
{
    var chunks = await context.MapAsync(
        "chunk",
        request.Chunks,
        itemKey: chunk => $"{chunk.From}-{chunk.To}",
        child: chunk => FanOutJoinJobs.SumRange(chunk),
        ct
    );

    if (!chunks.Succeeded)
    {
        await context.FailAsync("a chunk failed", ct);
    }

    return new SumResult(chunks.Items.Sum(item => item.Outcome.ValueOrThrow().Value));
}
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/200-durable-execution/212-fan-out-join
```

Its output must contain:

```text
sum 1..1000 = 500500
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- A child's name on the job reads is its `IdempotencyKey`: `{map}/{key}` for a map's child. List a parent's children with `acta.Ledger.ListJobsAsync(new ListJobsQuery(Parent: parent.JobRef))`.
- A failed or cancelled child never throws in the parent by itself. The wait answers an outcome: call `ThrowIfAnyFailed()` to fail with it, or branch on `Failed`.
- The parent wakes only when the child it is waiting on lands, so it can run several times before the group is done. Keep the work before the wait in a step.
- A group does not limit how many of its children run at once; that is `ConcurrencyLimit` on the child's definition.
- `"chunk"` is how the parent finds the children it already started. A renamed child is new work: every chunk is added up again.
- A parent and its children are each stored under their own job name. The names in `[Job("add-numbers")]` and `[Job("sum-range")]`, and the namespace in `Run<FanOutJoinJobs>("fan-out-join")`, are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `AddNumbers` is stored with each job as its input, and `SumResult` as its result. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `add-numbers-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/200-durable-execution/212-fan-out-join/fan-out-join.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to fan out to child jobs with Map or WaitChildren](/learn/215-map-wait-children.md)
