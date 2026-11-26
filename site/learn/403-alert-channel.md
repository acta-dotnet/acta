# How to send alerts to your own channel

`AddAlertChannel` declares where alerts go, under a name of your choice, and an alert names the channel it is for.

## 1. Declare the channel on the worker

`w` is the worker builder of `j.Run("alert-channel", w => { w.AddManifest<AlertChannelJobs>(); ... })`, the form of `Run` that takes more than a manifest. Alert channels declare process-local delivery configuration. Alert rows persist only the selected channel name; endpoints and secrets stay in app configuration. MinSeverity = Warning suppresses lower-severity alerts at delivery.

The lines that matter:

```csharp
w.AddAlertChannel(
    "ops",
    AlertTransportKinds.Log,
    endpoint: "ops", // the log transport ignores the endpoint; a Slack channel passes its URL here
    o =>
    {
        o.MinSeverity = AlertSeverityCode.Warning;
    }
);
```

In `alert-channel.cs` (excerpt):

```csharp
w.AddManifest<AlertChannelJobs>();

w.AddAlertChannel(
    "ops",
    AlertTransportKinds.Log,
    endpoint: "ops", // the log transport ignores the endpoint; a Slack channel passes its URL here
    o =>
    {
        o.MinSeverity = AlertSeverityCode.Warning;
    }
);
```

## 2. Name the channel when you raise the alert

Route to the "ops" channel instead of the default.

The lines that matter:

```csharp
await context.AlertAsync(
    title: $"Low disk space on {input.Server}",
    message: $"Only {input.FreePercent}% free on {input.Server}.",
    severityCode: AlertSeverityCode.Error,
    channelName: "ops",
    deduplicationKey: $"disk:{input.Server}"
);
```

In `alert-channel.cs` (excerpt):

```csharp
[Job("check-disk-space")]
public async Task Handle(CheckDiskSpace input, JobContext context, CancellationToken ct)
{
    await Task.Delay(50, ct);

    if (input.FreePercent < 10)
    {
        await context.AlertAsync(
            title: $"Low disk space on {input.Server}",
            message: $"Only {input.FreePercent}% free on {input.Server}.",
            severityCode: AlertSeverityCode.Error,
            channelName: "ops",
            deduplicationKey: $"disk:{input.Server}"
        );
        Console.WriteLine($"[{input.Server}] low disk - alerted ops ({input.FreePercent}% free)");
        return;
    }

    Console.WriteLine($"[{input.Server}] disk OK ({input.FreePercent}% free)");
}
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/400-observability-and-alerts/403-alert-channel
```

Its output must contain:

```text
[db-server] low disk - alerted ops (4% free)
alert [Error] Low disk space on db-server -> channel 'ops'
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The name in `[Job("check-disk-space")]` is stored with every job. Treat it as permanent once jobs exist under it: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `CheckDiskSpace` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `check-disk-space-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/400-observability-and-alerts/403-alert-channel/alert-channel.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to route alerts to Slack from configuration](/learn/405-real-alert-routing.md)
