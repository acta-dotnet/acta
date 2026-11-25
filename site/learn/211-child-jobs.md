# How to start child jobs and wait for them

A parent starts child jobs by name, suspends without holding a worker until every child has finished, and reads their results.

## 1. Start each child under a name

On a replay of the parent, the same name answers the child that is already there, so no child starts twice.

The lines that matter:

```csharp
var bottom = await context.EnqueueChildAsync("bottom", new RollSnowball("bottom", input.FailPart == "bottom"), ct);
var middle = await context.EnqueueChildAsync("middle", new RollSnowball("middle", input.FailPart == "middle"), ct);
var head = await context.EnqueueChildAsync("head", new RollSnowball("head", input.FailPart == "head"), ct);
```

In `child-jobs.cs` (excerpt):

```csharp
var bottom = await context.EnqueueChildAsync("bottom", new RollSnowball("bottom", input.FailPart == "bottom"), ct);
var middle = await context.EnqueueChildAsync("middle", new RollSnowball("middle", input.FailPart == "middle"), ct);
var head = await context.EnqueueChildAsync("head", new RollSnowball("head", input.FailPart == "head"), ct);

var joined = await context.WaitChildrenAsync([bottom, middle, head], ct);
foreach (var outcome in joined.Failed)
{
    await context.FailAsync($"child {outcome.JobRef} ended {outcome.Status}; see its job events for the reason", ct);
}
```

## 2. Wait for all of them, and decide what a failed child means

The parent parks, holding no executor, and wakes as the children it waits on land, so it can run again more than once before every child is terminal. A failed child does not throw here: the wait lists it, and the parent decides. `FailAsync` ends the handler there, so the results are read only when all three succeeded.

The lines that matter:

```csharp
var joined = await context.WaitChildrenAsync([bottom, middle, head], ct);
foreach (var outcome in joined.Failed)
{
    await context.FailAsync($"child {outcome.JobRef} ended {outcome.Status}; see its job events for the reason", ct);
}
```

In `child-jobs.cs` (excerpt):

```csharp
var bottom = await context.EnqueueChildAsync("bottom", new RollSnowball("bottom", input.FailPart == "bottom"), ct);
var middle = await context.EnqueueChildAsync("middle", new RollSnowball("middle", input.FailPart == "middle"), ct);
var head = await context.EnqueueChildAsync("head", new RollSnowball("head", input.FailPart == "head"), ct);

var joined = await context.WaitChildrenAsync([bottom, middle, head], ct);
foreach (var outcome in joined.Failed)
{
    await context.FailAsync($"child {outcome.JobRef} ended {outcome.Status}; see its job events for the reason", ct);
}

var b = await context.GetChildResultAsync<Snowball>(bottom.JobId, ct);
var m = await context.GetChildResultAsync<Snowball>(middle.JobId, ct);
var h = await context.GetChildResultAsync<Snowball>(head.JobId, ct);
```

## 3. Read each child's result

The lines that matter:

```csharp
var b = await context.GetChildResultAsync<Snowball>(bottom.JobId, ct);
var m = await context.GetChildResultAsync<Snowball>(middle.JobId, ct);
var h = await context.GetChildResultAsync<Snowball>(head.JobId, ct);
```

In `child-jobs.cs` (excerpt):

```csharp
var joined = await context.WaitChildrenAsync([bottom, middle, head], ct);
foreach (var outcome in joined.Failed)
{
    await context.FailAsync($"child {outcome.JobRef} ended {outcome.Status}; see its job events for the reason", ct);
}

var b = await context.GetChildResultAsync<Snowball>(bottom.JobId, ct);
var m = await context.GetChildResultAsync<Snowball>(middle.JobId, ct);
var h = await context.GetChildResultAsync<Snowball>(head.JobId, ct);

var height = b.Diameter + m.Diameter + h.Diameter;
Console.WriteLine($"[{input.Name}] stacked {b.Diameter} + {m.Diameter} + {h.Diameter} = {height}cm tall");
return new FinishedSnowman(input.Name, height);
```

## 4. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/200-durable-execution/211-child-jobs
```

Its output must contain:

```text
[Frosty] stacked 60 + 40 + 20 = 120cm tall
snowman finished: FinishedSnowman { Name = Frosty, HeightCm = 120 }
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- `"bottom"`, `"middle"` and `"head"` are how `build-snowman` finds the children it already started when it runs again. A renamed child is new work: a second snowball is rolled.
- A parent and its children are each stored under their own job name. The names in `[Job("build-snowman")]` and `[Job("roll-snowball")]`, and the namespace in `Run<ChildJobsManifest>("child-jobs")`, are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `BuildSnowman` is stored with each job as its input, and `FinishedSnowman` as its result. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `build-snowman-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## The lab behind it: child jobs are ordinary jobs; the join is a latch

This program is an Engineering Lab: beside the how-to it prints the rows that show what happened, and its notes weigh the design against the alternatives.

### The problem

Parallel sub-work needs independent execution and failure evidence, while the parent must wait without
holding a process or worker.

### Common approaches

- Run tasks in memory and join before the handler returns.
- Use durable steps inside one job identity.
- Create independently claimable child jobs and durable parent-owned latches.
- Move the graph to an external workflow engine.

### Why this design

Acta children are normal jobs with their own retries, workers, results, and events. The parent suspends
without a lease; child terminal outcomes set checkpoints owned by the parent, which later re-enters and
joins the results.

This lab enqueues each child with `EnqueueChildAsync` and waits for all of them with one `WaitChildrenAsync`, so
every latch is visible. When the children come from a list, `MapAsync` does the same over the same latches
in one call; lab 215 shows both, and lab 212 uses `MapAsync` for a map-reduce.

### Trade-offs

Independent jobs create more rows, claims, serialization, and failure policy than steps. The parent
handler still replays, and child names/latches are durable contract keys.

### Run the experiment

```bash
dotnet run --project learn/200-durable-execution/211-child-jobs
```

### Rows to inspect

Run with `--all-columns` to execute the visible `SELECT *` Explore query first. The default Notice
queries select the fields that prove the lesson, and the text below explains their meaning.

While children run, `jobs_view` shows a suspended, unleased parent plus independently executing children
linked by `parent_job_id`/`lineage_root_job_id`. `checkpoints_view` shows pending child latches. The final
snapshot proves the parent resumed on a later execution.

### Break it

Run the built-in child failure:

```bash
dotnet run --project learn/200-durable-execution/211-child-jobs -- --fail-child
```

The head child exhausts two attempts, the parent resumes from its latch and ends failed, and the program
prints both terminal rows instead of waiting only for success. Expected framework stack traces are
suppressed; `events_view` retains the complete failure evidence. Continue with lab 219 for explicit
child-failure outcome policy.

### When not to use

Prefer steps when work belongs to one identity, needs no independent ownership, and row/claim overhead
matters. Prefer child jobs for separate retries, parallelism, observability, or worker namespaces. Use a
workflow engine for very large or externally authored graphs.

### Source trail

- [The related Engineering Lab](https://github.com/acta-dotnet/acta/blob/main/docs/engineering-labs.md)
- [`child-jobs.cs`](https://github.com/acta-dotnet/acta/blob/main/learn/200-durable-execution/211-child-jobs/child-jobs.cs)
- [`JobContext.cs`](https://github.com/acta-dotnet/acta/blob/main/src/Acta/Handlers/JobContext.cs)
- [`ListStaleJobChildLatches.sqlite.sql`](https://github.com/acta-dotnet/acta/blob/main/src/Acta/Operations/Execution/ListStaleJobChildLatches/ListStaleJobChildLatches.sqlite.sql)

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/200-durable-execution/211-child-jobs/child-jobs.cs)

Verified with every Acta release

`UseLocalDatabase` and `LearnLab` are helpers of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to call another job and use its result](/learn/213-call-child.md)
