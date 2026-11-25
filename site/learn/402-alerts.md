# How to raise an alert from a handler

`AlertAsync` in a handler raises an alert for the people who operate the system, and `operations.Alerts` reads it back.

## 1. Raise the alert from the handler

No channel name routes to the implicit "default" channel (log transport). The database stores only the channel name; delivery configuration comes from worker startup.

The lines that matter:

```csharp
await context.AlertAsync(
    title: $"Backup verification failed: {input.FolderName}",
    message: $"The nightly backup of '{input.FolderName}' is missing or corrupt.",
    severityCode: AlertSeverityCode.Error,
    deduplicationKey: $"backup-failed:{input.FolderName}",
    ct: ct
);
```

In `alerts.cs` (excerpt):

```csharp
[Job("verify-backup")]
public async Task Handle(VerifyBackup input, JobContext context, CancellationToken ct)
{
    await Task.Delay(50, ct);

    if (!input.Healthy)
    {
        await context.AlertAsync(
            title: $"Backup verification failed: {input.FolderName}",
            message: $"The nightly backup of '{input.FolderName}' is missing or corrupt.",
            severityCode: AlertSeverityCode.Error,
            deduplicationKey: $"backup-failed:{input.FolderName}",
            ct: ct
        );
        Console.WriteLine($"[{input.FolderName}] backup is bad - alert raised");
        return;
    }

    Console.WriteLine($"[{input.FolderName}] backup verified OK");
}
```

## 2. Read the alerts back

An alert is a row: the list answers its severity, its channel, and whether it was delivered.

The lines that matter:

```csharp
var alerts = await queries.Alerts.ListAsync(new ListAlertsQuery(JobNamespace: "alerts"));
```

In `alerts.cs` (excerpt):

```csharp
// Handler raises an operator alert; read it back through the read-only operator query surface.
await jobs.EnqueueAsync(new VerifyBackup("photos", Healthy: false));
await Task.Delay(800);

var queries = host.Services.GetRequiredService<IActaOperations>();

var alerts = await queries.Alerts.ListAsync(new ListAlertsQuery(JobNamespace: "alerts"));
foreach (var alert in alerts.Items)
{
    Console.WriteLine($"alert [{alert.Severity}] {alert.Title} -> channel '{alert.ChannelName}', delivery {alert.DeliveryStatus}");
}

await host.StopAsync();
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/400-observability-and-alerts/402-alerts
```

Its output must contain:

```text
[photos] backup is bad - alert raised
alert [Error] Backup verification failed: photos -> channel 'default'
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The `AlertAsync` call is a bare line, so it runs again on every re-entry of the handler: without a `deduplicationKey` each run inserts another alert. Raise it in a step, or give it a key.
- `AlertAsync` answers its `AlertRef`, and `acta.Alerts.ResolveAsync(alertRef)` resolves it. An alert raised with a key resolves with `ctx.ResolveAlertAsync(key, ct)`.
- The row is written at once; delivery to the channel runs on the `sys.alerts` pass, within about a minute.
- The name in `[Job("verify-backup")]` and the namespace in `Run<AlertsJobs>("alerts")` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `VerifyBackup` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `verify-backup-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/400-observability-and-alerts/402-alerts/alerts.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to send alerts to your own channel](/learn/403-alert-channel.md)
