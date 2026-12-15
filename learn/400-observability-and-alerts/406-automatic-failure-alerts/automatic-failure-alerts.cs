// How to get an alert when a job fails
// A failing job raises an alert by itself, with nothing set and no `AlertAsync` in the handler. Repeats of the same
// job's failure count up on one alert rather than opening new ones, and `AlertProfile` on a job changes when it alerts.

using Acta;
using Acta.Learn.AutomaticFailureAlerts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("automatic-failure-alerts")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<AutomaticFailureAlertsJobs>();
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

Console.WriteLine("Two jobs that always fail: one with its alerts turned off, then one with nothing set...");
var silent = await jobs.CallAsync(new RefreshCache("prices"));
var outcome = await jobs.EnqueueAsync(new ProcessReport("monthly-2024-06"));

// Let the job fail twice (well under the default AlertFailureThreshold of 3). The handler delays 2 s per
// attempt, so the third attempt is still Executing when the second failure is read.
while ((await jobs.GetAsync(outcome))!.FailureCount < 2)
{
    await Task.Delay(200);
}

// Cancel during the third attempt to keep the lesson to the FirstFailure stage only.
// (Three or more retryable failures would trigger a separate ThresholdReached alert. The cancel
// ends the job as Cancelled at once; the third attempt's own throw lands after it and changes nothing.)
Console.WriteLine("Cancelling job to stay in the FirstFailure stage...");
await jobs.CancelAsync(outcome, "demo cancelled after two failures");

// Automatic alerts are NOT raised at failure time. The sys.alerts permanent job on a
// `* * * * *` (every-minute) sweep generates them, and a sweep reads only events older than two command
// timeouts (60 s by default), so the row appears one to two minutes after the failure. A sweep
// that falls between the two failures crossing that age raises the alert with one occurrence and
// the next sweep adds the second, so the poll waits until the alert shows both.
Console.WriteLine("waiting for the sys.alerts sweep, one to two minutes...");
var deadline = DateTime.UtcNow.AddSeconds(150);
ListAlertsResponse? alertPage = null;
while (DateTime.UtcNow < deadline)
{
    alertPage = await jobs.Alerts.ListAsync(new ListAlertsQuery(Job: outcome.JobRef));
    if (alertPage.Items.Any(alert => alert.OccurrenceCount >= 2))
        break;
    await Task.Delay(2000);
}

if (alertPage is null || alertPage.Items.Count == 0)
{
    Console.WriteLine("No alert arrived within the poll window.");
}
else
{
    foreach (var alert in alertPage.Items)
    {
        Console.WriteLine(
            $"alert kind={alert.Kind} severity={alert.Severity} "
                + $"occurrences={alert.OccurrenceCount} channel='{alert.ChannelName}' delivery={alert.DeliveryStatus}"
        );
        Console.WriteLine($"  title: {alert.Title}");
    }
}

// The same sweep read refresh-cache's failures, which came first, and raised nothing for them.
var silentAlerts = await jobs.Alerts.ListAsync(new ListAlertsQuery(Job: silent.JobRef));
Console.WriteLine($"refresh-cache ended {silent.Status} and raised {silentAlerts.Items.Count} alerts");

await host.StopAsync();

namespace Acta.Learn.AutomaticFailureAlerts
{
    public sealed record ProcessReport(string ReportId);

    public static class ProcessReportJob
    {
        // learn: 1. A job alerts on failure with nothing set
        // No alert setting is on this job. Its first failed attempt raises a warning on the `default` channel, which
        // writes to the log until the app configures it. `Backoff = "0s"` skips the wait between retries, and the
        // program cancels the job during its third attempt, so the alert stays at its first stage.
        [Job("process-report", MaxAttempts = 10, Backoff = "0s")]
        // learn: end
        public static async Task Handle(ProcessReport input, CancellationToken ct)
        {
            await Task.Delay(2000, ct);
            throw new InvalidOperationException($"Report store unavailable for '{input.ReportId}'.");
        }
    }

    public sealed record RefreshCache(string Name);

    public static class RefreshCacheJob
    {
        // learn: 2. Change when a job alerts, or turn its alerts off
        // `AlertProfile` decides it for one job. `None` raises nothing, for work whose failure nobody needs to hear
        // about; `OnFinalFailure` waits until the job has failed for good. `AlertChannelName` sends the job's alerts
        // to another channel, and `RunbookUrl` goes out with each of them.
        [Job("refresh-cache", AlertProfile = AlertProfile.None, MaxAttempts = 2, Backoff = "0s")]
        // learn: end
        public static void Handle(RefreshCache cache) => throw new InvalidOperationException($"Cache '{cache.Name}' is unreachable.");
    }
}
