# How to get an alert when a job fails

A failing job raises an alert by itself, with nothing set and no `AlertAsync` in the handler. Repeats of the same job's failure count up on one alert rather than opening new ones, and `AlertProfile` on a job changes when it alerts.

## 1. A job alerts on failure with nothing set

No alert setting is on this job. Its first failed attempt raises a warning on the `default` channel, which writes to the log until the app configures it. `Backoff = "0s"` skips the wait between retries, and the program cancels the job during its third attempt, so the alert stays at its first stage.

The lines that matter:

```csharp
[Job("process-report", MaxAttempts = 10, Backoff = "0s")]
```

In `automatic-failure-alerts.cs` (excerpt):

```csharp
public static class ProcessReportJob
{
    [Job("process-report", MaxAttempts = 10, Backoff = "0s")]
    public static async Task Handle(ProcessReport input, CancellationToken ct)
    {
        await Task.Delay(2000, ct);
        throw new InvalidOperationException($"Report store unavailable for '{input.ReportId}'.");
    }
}
```

## 2. Change when a job alerts, or turn its alerts off

`AlertProfile` decides it for one job. `None` raises nothing, for work whose failure nobody needs to hear about; `OnFinalFailure` waits until the job has failed for good. `AlertChannelName` sends the job's alerts to another channel, and `RunbookUrl` goes out with each of them.

The lines that matter:

```csharp
[Job("refresh-cache", AlertProfile = AlertProfileCode.None, MaxAttempts = 2, Backoff = "0s")]
```

In `automatic-failure-alerts.cs` (excerpt):

```csharp
public static class RefreshCacheJob
{
    [Job("refresh-cache", AlertProfile = AlertProfileCode.None, MaxAttempts = 2, Backoff = "0s")]
    public static void Handle(RefreshCache cache) => throw new InvalidOperationException($"Cache '{cache.Name}' is unreachable.");
}
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/400-observability-and-alerts/406-automatic-failure-alerts
```

Its output must contain:

```text
Cancelling job to stay in the FirstFailure stage...
alert kind=FirstFailure severity=Warning occurrences=2 channel='default'
refresh-cache ended Failed and raised 0 alerts
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- With nothing set, a job alerts on its first failed attempt, again when its failures in a row reach `AlertFailureThreshold`, and when it fails for good. `AlertProfile` on the job changes that, and `None` turns it off for that job.
- Automatic alerts go to the `default` channel unless the job names another with `AlertChannelName`. Until the app configures it, `default` writes to the log.
- The alert is not instant: `sys.alerts` turns failure events into alerts once a minute, so one appears up to about two minutes after the failure.
- The names in `[Job("process-report")]` and `[Job("refresh-cache")]` are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `ProcessReport` and `RefreshCache` are stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `process-report-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/400-observability-and-alerts/406-automatic-failure-alerts/automatic-failure-alerts.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to raise an alert from a handler](/learn/402-alerts.md)
