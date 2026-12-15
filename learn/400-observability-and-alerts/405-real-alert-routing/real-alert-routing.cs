// How to route alerts to Slack from configuration
// An alert channel posts to a Slack webhook whose URL comes from configuration, and logs when none is set. A
// deduplication key collapses repeats of one incident into one alert.
using Acta;
using Acta.Learn.RealAlertRouting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("real-alert-routing")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);

    j.AddWorker<RealAlertRoutingJobs>(w =>
    {
        // learn: 1. Declare a Slack channel with its URL from configuration
        // Built-in Slack incoming-webhook transport, with the webhook URL from configuration
        // (Alerts:SlackWebhookUrl). Without one the channel logs instead, so a plain run sends nothing.
        // Acta SQL stores only channel_name = "ops-slack" either way.
        // MinSeverity = Warning suppresses lower-severity alerts at delivery.
        var webhookUrl = builder.Configuration["Alerts:SlackWebhookUrl"];
        w.AddAlertChannel(
            "ops-slack",
            webhookUrl is null ? AlertTransportKinds.Log : AlertTransportKinds.SlackWebhook,
            endpoint: webhookUrl ?? "ops-slack",
            o =>
            {
                o.MinSeverity = AlertSeverity.Warning;
            }
        );
        // learn: end
    });
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

// The shared deduplicationKey collapses both reports onto a single alert row (OccurrenceCount = 2).
var first = await jobs.EnqueueAsync(new QueueDepthCheck("orders", Depth: 12_000));
var second = await jobs.EnqueueAsync(new QueueDepthCheck("orders", Depth: 13_500));
(await first.WaitAsync()).ThrowIfFailed();
(await second.WaitAsync()).ThrowIfFailed();

var alerts = await jobs.Alerts.ListAsync(new ListAlertsQuery(JobNamespace: "real-alert-routing", UnresolvedOnly: true));
foreach (var alert in alerts.Items)
{
    Console.WriteLine(
        $"alert [{alert.Severity}] {alert.Title} -> '{alert.ChannelName}' x{alert.OccurrenceCount}, delivery {alert.DeliveryStatus}"
    );

    // The incident is over for this run, so a later run opens an alert of its own and counts from one again.
    await jobs.Alerts.ResolveAsync(alert.AlertRef);
}

await host.StopAsync();

namespace Acta.Learn.RealAlertRouting
{
    public sealed record QueueDepthCheck(string Queue, int Depth);

    public sealed class QueueDepthCheckJob
    {
        [Job("queue-depth-check")]
        public async Task Handle(QueueDepthCheck input, JobContext ctx, CancellationToken ct)
        {
            await Task.Delay(50, ct);

            if (input.Depth > 10_000)
            {
                // learn: 2. Raise the alerts of one incident under one key
                // deduplicationKey ties repeats together onto one open incident row. The program enqueues two
                // checks of the same queue: both raise under one key and fold into one alert that counts two.
                await ctx.AlertAsync(
                    title: $"Queue backlog: {input.Queue}",
                    message: $"'{input.Queue}' depth is {input.Depth}, above the 10k threshold.",
                    severityCode: AlertSeverity.Error,
                    channelName: "ops-slack",
                    deduplicationKey: $"queue-depth:{input.Queue}"
                );
                // learn: end
                Console.WriteLine($"[{input.Queue}] depth {input.Depth} - alerted ops-slack");
                return;
            }

            Console.WriteLine($"[{input.Queue}] depth {input.Depth} OK");
        }
    }
}
