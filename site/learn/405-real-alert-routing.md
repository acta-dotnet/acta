# How to route alerts to Slack from configuration

An alert channel posts to a Slack webhook whose URL comes from configuration, and logs when none is set. A deduplication key collapses repeats of one incident into one alert.

## 1. Declare a Slack channel with its URL from configuration

Built-in Slack incoming-webhook transport, with the webhook URL from configuration (Alerts:SlackWebhookUrl). Without one the channel logs instead, so a plain run sends nothing. Acta SQL stores only channel_name = "ops-slack" either way. MinSeverity = Warning suppresses lower-severity alerts at delivery.

The lines that matter:

```csharp
var webhookUrl = builder.Configuration["Alerts:SlackWebhookUrl"];
w.AddAlertChannel(
    "ops-slack",
    webhookUrl is null ? AlertTransportKinds.Log : AlertTransportKinds.SlackWebhook,
    endpoint: webhookUrl ?? "ops-slack",
    o =>
    {
        o.MinSeverity = AlertSeverityCode.Warning;
    }
);
```

In `real-alert-routing.cs` (excerpt):

```csharp
w.AddManifest<RealAlertRoutingJobs>();

var webhookUrl = builder.Configuration["Alerts:SlackWebhookUrl"];
w.AddAlertChannel(
    "ops-slack",
    webhookUrl is null ? AlertTransportKinds.Log : AlertTransportKinds.SlackWebhook,
    endpoint: webhookUrl ?? "ops-slack",
    o =>
    {
        o.MinSeverity = AlertSeverityCode.Warning;
    }
);
```

## 2. Raise the alerts of one incident under one key

deduplicationKey ties repeats together onto one open incident row. The program enqueues two checks of the same queue: both raise under one key and fold into one alert that counts two.

The lines that matter:

```csharp
await context.AlertAsync(
    title: $"Queue backlog: {input.Queue}",
    message: $"'{input.Queue}' depth is {input.Depth}, above the 10k threshold.",
    severityCode: AlertSeverityCode.Error,
    channelName: "ops-slack",
    deduplicationKey: $"queue-depth:{input.Queue}"
);
```

In `real-alert-routing.cs` (excerpt):

```csharp
[Job("queue-depth-check")]
public async Task Handle(QueueDepthCheck input, JobContext context, CancellationToken ct)
{
    await Task.Delay(50, ct);

    if (input.Depth > 10_000)
    {
        await context.AlertAsync(
            title: $"Queue backlog: {input.Queue}",
            message: $"'{input.Queue}' depth is {input.Depth}, above the 10k threshold.",
            severityCode: AlertSeverityCode.Error,
            channelName: "ops-slack",
            deduplicationKey: $"queue-depth:{input.Queue}"
        );
        Console.WriteLine($"[{input.Queue}] depth {input.Depth} - alerted ops-slack");
        return;
    }

    Console.WriteLine($"[{input.Queue}] depth {input.Depth} OK");
}
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/400-observability-and-alerts/405-real-alert-routing
```

Its output must contain:

```text
alert [Error] Queue backlog: orders -> 'ops-slack' x2
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The name in `[Job("queue-depth-check")]` is stored with every job. Treat it as permanent once jobs exist under it: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `QueueDepthCheck` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `queue-depth-check-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/400-observability-and-alerts/405-real-alert-routing/real-alert-routing.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to escalate an alert as failures add up](/learn/411-alert-escalation.md)
