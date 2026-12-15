# How to read why a job did what it did

The append-only event history answers why a job did what it did. `ListEventsAsync` reads one job's timeline, and `ListJobsQuery` with `Parent` finds the children whose timelines belong beside it.

## 1. Read the timeline of the job and its children

A timeline is one job's, so read the parent's and then each child's. The parent starts a `collect` child that fails with "data origin unavailable", which is the reason the child's timeline shows. Events are returned newest-first; reverse to print in chronological order.

The lines that matter:

```csharp
var children = await jobs.ListAsync(new ListJobsQuery(Parent: parent));
var events = new List<ListEventsItem>();
foreach (var job in children.Items.Select(child => child.JobRef).Prepend(parent.JobRef))
{
    var page = await jobs.Ledger.ListEventsAsync(new ListEventsQuery(Job: job, PageSize: 100));
    events.AddRange(page.Items.Reverse());
}
```

In `read-event-timeline.cs` (excerpt):

```csharp
Console.WriteLine($"parent finished with status: {finished.Status}");

Console.WriteLine("event timeline for the lineage:");

var children = await jobs.ListAsync(new ListJobsQuery(Parent: parent));
var events = new List<ListEventsItem>();
foreach (var job in children.Items.Select(child => child.JobRef).Prepend(parent.JobRef))
{
    var page = await jobs.Ledger.ListEventsAsync(new ListEventsQuery(Job: job, PageSize: 100));
    events.AddRange(page.Items.Reverse());
}
foreach (var e in events)
{
    var details = e.DetailsText is { } d ? $" {d}" : "";
    var msg = e.Message is { } m ? $" ({m})" : "";
    Console.WriteLine($"  [{e.JobRef}] {e.EventCode}{details}{msg}");
}
```

## 2. The job it acts on

`read-event-timeline.cs` (excerpt):

```csharp
// Parent starts a child that gathers data; the child fails deliberately to show a failure reason on the timeline.
[Job("run-report", MaxAttempts = 1)]
public static async Task HandleParent(RunReport input, JobContext ctx)
{
    Console.WriteLine($"[run-report] starting data collection for {input.Period}");
    var collected = await ctx.CallChildAsync("collect", new CollectData(input.Period));
    if (!collected.Succeeded)
    {
        await ctx.FailAsync($"data collection failed for {input.Period}");
    }
}
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/400-observability-and-alerts/404-read-event-timeline
```

Its output must contain:

```text
parent finished with status: Failed
(data collection failed for q4-2024)
(data origin unavailable)
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- A timeline starts at the first attempt. The enqueue is the job's row, `CreatedAtUtc`, not an event.
- A wait writes two events at one instant: `job.execution-yielded` and `job.suspended`. A sleep writes `job.execution-yielded` and `job.slept`.
- A timeline is one job's. `new ListJobsQuery(Parent: parent)` finds a job's children, and each child has a timeline of its own.
- `"collect"` is how `run-report` finds the child it already started. A renamed child is new work.
- A parent and its children are each stored under their own job name. The names in `[Job("run-report")]` and `[Job("collect-data")]`, and the namespace in `[assembly: JobNamespace("read-event-timeline")]`, are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `RunReport` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `run-report-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/400-observability-and-alerts/404-read-event-timeline/read-event-timeline.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to list and page through jobs](/learn/409-operator-queries.md)
