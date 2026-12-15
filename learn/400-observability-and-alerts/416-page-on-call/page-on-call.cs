// How to page the on-call from a job, and stand the page down
// A job that watches a backlog raises one critical alert under a key of its own, however often it sees the
// problem, and resolves it by that key when the problem is gone. Someone on call acknowledges it in between.
using Acta;
using Acta.Learn.PageOnCall;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("page-on-call")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<PageOnCallJobs>();
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

// The watch starts on a short backlog: nothing to page, and a page an interrupted earlier run left open is stood down.
(await jobs.CallAsync(new CheckBacklog(Waiting: 8))).ThrowIfFailed();

// Then it sees a long backlog twice. Both raise under the same key, so there is one page, counted twice.
(await jobs.CallAsync(new CheckBacklog(Waiting: 240))).ThrowIfFailed();
(await jobs.CallAsync(new CheckBacklog(Waiting: 310))).ThrowIfFailed();
var open = await jobs.Alerts.ListAsync(new ListAlertsQuery(JobNamespace: "page-on-call", UnresolvedOnly: true));
var raised = open.Items.Single(alert => alert.Title == "Order backlog is growing");
var page = raised.AlertRef;
Console.WriteLine($"Two long backlogs, 1 page open, seen {raised.OccurrenceCount} times, severity {raised.Severity}");

// learn: 2. Acknowledge it from outside
// Whoever takes the page says so. An acknowledged alert is still open: it tells the others that someone is on it.
await jobs.Alerts.AcknowledgeAsync(page, reasonMessage: "ana is looking");

// learn: end
var taken = await jobs.Alerts.GetAsync(page);
Console.WriteLine($"Acknowledged: {taken!.AcknowledgedAtUtc is not null}, resolved: {taken.ResolvedAtUtc is not null}");

// The backlog drains, and the next watch stands the page down.
(await jobs.CallAsync(new CheckBacklog(Waiting: 12))).ThrowIfFailed();
var closed = await jobs.Alerts.GetAsync(page);
Console.WriteLine($"Backlog drained, resolved: {closed!.ResolvedAtUtc is not null}");

await host.StopAsync();

namespace Acta.Learn.PageOnCall
{
    public sealed record CheckBacklog(int Waiting);

    public sealed class WatchBacklogJob
    {
        [Job("watch-backlog")]
        public async Task Handle(CheckBacklog backlog, JobContext ctx)
        {
            if (backlog.Waiting > 100)
            {
                // learn: 1. Raise the page under a key
                // The key names the incident, not the job that saw it. While an alert with this key is open in the
                // namespace, raising it again adds to that alert and opens no second one.
                await ctx.AlertAsync(
                    "Order backlog is growing",
                    $"{backlog.Waiting} orders are waiting to be packed.",
                    AlertSeverity.Critical,
                    deduplicationKey: "backlog:orders"
                );
                // learn: end
                return;
            }

            // learn: 3. Stand it down from the job
            // The job that sees the problem gone resolves the alert by the same key. It answers false when none was
            // open, so the watch can call it every time.
            await ctx.ResolveAlertAsync("backlog:orders", reasonMessage: "backlog drained");
            // learn: end
        }
    }
}
