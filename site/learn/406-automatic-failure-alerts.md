# How to get an alert when a job fails

A failing job raises an alert by itself, with no `AlertAsync` in the handler. `AlertProfile` on the job says when, and repeats of the same job's failure count up on one alert rather than opening new ones.

## 1. Say on the job when its failures alert, and where

AlertProfile = OnFailure + AlertChannelName routes automatic alerts to the "default" log channel. RunbookUrl surfaces on the delivered alert log line (LogAlertTransport prints runbook=...), not on list queries. Backoff = 0s skips the wait between retries. The program cancels the job during its third attempt, so the alert stays at the FirstFailure stage.

The lines that matter:

```csharp
[Job(
    "process-report",
    AlertProfile = AlertProfileCode.OnFailure,
    AlertChannelName = "default",
    RunbookUrl = "https://runbooks.example.com/process-report",
    MaxAttempts = 10,
    Backoff = "0s"
)]
```

In `automatic-failure-alerts.cs` (excerpt):

```csharp
public static class ProcessReportJob
{
    [Job(
        "process-report",
        AlertProfile = AlertProfileCode.OnFailure,
        AlertChannelName = "default",
        RunbookUrl = "https://runbooks.example.com/process-report",
        MaxAttempts = 10,
        Backoff = "0s"
    )]
    public static async Task Handle(ProcessReport input, CancellationToken ct)
    {
        await Task.Delay(2000, ct);
        throw new InvalidOperationException($"Report store unavailable for '{input.ReportId}'.");
    }
}
```

## 2. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/400-observability-and-alerts/406-automatic-failure-alerts
```

Its output must contain:

```text
Cancelling job to stay in the FirstFailure stage...
alert kind=FirstFailure severity=Warning occurrences=2 channel='default'
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The alert is not instant: `sys.alerts` turns failure events into alerts once a minute, so one appears up to about two minutes after the failure.
- The name in `[Job("process-report")]` is stored with every job. Treat it as permanent once jobs exist under it: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `ProcessReport` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `process-report-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/400-observability-and-alerts/406-automatic-failure-alerts/automatic-failure-alerts.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to raise an alert from a handler](/learn/402-alerts.md)
