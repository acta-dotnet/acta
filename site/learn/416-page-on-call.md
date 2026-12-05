# How to page the on-call from a job, and stand the page down

A job that watches a backlog raises one critical alert under a key of its own, however often it sees the problem, and resolves it by that key when the problem is gone. Someone on call acknowledges it in between.

## 1. Raise the page under a key

The key names the incident, not the job that saw it. While an alert with this key is open in the namespace, raising it again adds to that alert and opens no second one.

The lines that matter:

```csharp
await ctx.AlertAsync(
    "Order backlog is growing",
    $"{backlog.Waiting} orders are waiting to be packed.",
    AlertSeverityCode.Critical,
    deduplicationKey: "backlog:orders"
);
```

In `page-on-call.cs` (excerpt):

```csharp
public sealed class WatchBacklogJob
{
    [Job("watch-backlog")]
    public async Task Handle(CheckBacklog backlog, JobContext ctx)
    {
        if (backlog.Waiting > 100)
        {
            await ctx.AlertAsync(
                "Order backlog is growing",
                $"{backlog.Waiting} orders are waiting to be packed.",
                AlertSeverityCode.Critical,
                deduplicationKey: "backlog:orders"
            );
            return;
        }

        await ctx.ResolveAlertAsync("backlog:orders", reasonMessage: "backlog drained");
    }
}
```

## 2. Acknowledge it from outside

Whoever takes the page says so. An acknowledged alert is still open: it tells the others that someone is on it.

The lines that matter:

```csharp
await jobs.Alerts.AcknowledgeAsync(page, reasonMessage: "ana is looking");
```

In `page-on-call.cs` (excerpt):

```csharp
await jobs.Alerts.AcknowledgeAsync(page, reasonMessage: "ana is looking");
var taken = await jobs.Alerts.GetAsync(page);
Console.WriteLine($"Acknowledged: {taken!.AcknowledgedAtUtc is not null}, resolved: {taken.ResolvedAtUtc is not null}");
```

## 3. Stand it down from the job

The job that sees the problem gone resolves the alert by the same key. It answers false when none was open, so the watch can call it every time.

The lines that matter:

```csharp
await ctx.ResolveAlertAsync("backlog:orders", reasonMessage: "backlog drained");
```

In `page-on-call.cs` (excerpt):

```csharp
public sealed class WatchBacklogJob
{
    [Job("watch-backlog")]
    public async Task Handle(CheckBacklog backlog, JobContext ctx)
    {
        if (backlog.Waiting > 100)
        {
            await ctx.AlertAsync(
                "Order backlog is growing",
                $"{backlog.Waiting} orders are waiting to be packed.",
                AlertSeverityCode.Critical,
                deduplicationKey: "backlog:orders"
            );
            return;
        }

        await ctx.ResolveAlertAsync("backlog:orders", reasonMessage: "backlog drained");
    }
}
```

## 4. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/400-observability-and-alerts/416-page-on-call
```

Its output must contain:

```text
Two long backlogs, 1 page open, seen 2 times, severity Critical
Acknowledged: True, resolved: False
Backlog drained, resolved: True
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The key names the incident. While an alert with that key is open in the namespace, raising it again adds to that alert and raises its count; once it is resolved, the next raise opens a new one.
- `ctx.ResolveAlertAsync(key)` resolves the open alert with that key, whichever job raised it, and answers whether one was open. A watch can call it every time it finds the backlog short.
- Acknowledging says someone is on it and leaves the alert open; resolving closes it. Neither changes a job.
- An alert a handler raises is delivered once. Acta sends reminders only for the alerts it raises itself, about a job that keeps failing, because it cannot know whether a handler's statement still holds.
- `AlertAsync` and `ResolveAlertAsync` are bare lines here, so they run again each time the handler is entered again. In a handler that retries, sleeps or waits, put each in a step: a raise that runs twice counts twice, and one that runs again after the resolve opens a new alert.
- The row is written at once; delivery to the channel runs on the `sys.alerts` pass, within about a minute. With no channel named, the alert goes to the `default` channel, which writes to the log: [Route alerts to Slack from configuration](/learn/405-real-alert-routing.md).
- The name in `[Job("watch-backlog")]` and the namespace in `[assembly: JobNamespace("page-on-call")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `CheckBacklog` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `watch-backlog-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## Check yourself

1. The watch sees the long backlog five times before anyone resolves the alert. How many alerts are open?
   - a) Five, one for each time
   - b) One, counted five times
   - c) None: only the first raise is kept
   - Answer: b. Every raise under a key that is already open adds to the open alert.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/400-observability-and-alerts/416-page-on-call/page-on-call.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to deliver alerts with a transport of your own](/learn/403-alert-channel.md)
