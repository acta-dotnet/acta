// How to deliver alerts with a transport of your own
// A transport is the code that carries an alert out: to a pager, a chat room, an SMS gateway. Register an
// `IAlertTransport`, and a channel names it by its kind.
using Acta;
using Acta.Learn.AlertChannel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("alert-channel")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddSingleton<FakePager>();

// learn: 2. Register it
// Acta finds every `IAlertTransport` the app registers, beside its built-in `log` and `slack-webhook`.
builder.Services.AddSingleton<IAlertTransport, PagerTransport>();

// learn: end

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<AlertChannelJobs>(w =>
    {
        // learn: 3. Declare a channel that names its kind
        // The second argument is the transport's `TransportKind`. The endpoint is handed to the transport with every
        // send, and stays in the app's configuration: the database stores the channel's name alone.
        w.AddAlertChannel("on-call", "pager", endpoint: "pager://on-call");
        // learn: end
    });
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();
var pager = host.Services.GetRequiredService<FakePager>();

await jobs.EnqueueAsync(new CheckDiskSpace("db-server", FreePercent: 4));

// Alerts are delivered by a pass that runs about once a minute, so the page arrives within about a minute.
Console.WriteLine("Waiting for the alert pass to deliver, up to about a minute...");
Console.WriteLine($"The pager got: {await pager.FirstPage.WaitAsync(TimeSpan.FromSeconds(150))}");

await host.StopAsync();

namespace Acta.Learn.AlertChannel
{
    public sealed record CheckDiskSpace(string Server, int FreePercent);

    // learn: 1. Write the transport
    // `SendAsync` gets the alert and the channel it is for, and answers how the send went instead of throwing:
    // `Delivered`, `Retryable` for a send to try again after a backoff, or `Permanent` for one to give up on. A send
    // has ten seconds, so pass the token on.
    public sealed class PagerTransport(FakePager pager) : IAlertTransport
    {
        public string TransportKind => "pager";

        public async Task<AlertSendStatus> SendAsync(AlertNotification alert, AlertTarget target, CancellationToken ct)
        {
            var accepted = await pager.PageAsync(target.Endpoint, $"[{alert.Severity}] {alert.Title}", ct);
            return accepted ? AlertSendStatus.Delivered : AlertSendStatus.Retryable;
        }
    }

    // learn: end

    public static class CheckDiskSpaceJob
    {
        [Job("check-disk-space")]
        public static async Task Handle(CheckDiskSpace input, JobContext ctx)
        {
            if (input.FreePercent < 10)
            {
                // learn: 4. Name the channel when you raise the alert
                // Without a channel name the alert goes to the namespace's `default` channel, which logs.
                await ctx.AlertAsync(
                    title: $"Low disk space on {input.Server}",
                    message: $"Only {input.FreePercent}% free on {input.Server}.",
                    severityCode: AlertSeverityCode.Error,
                    channelName: "on-call"
                );
                // learn: end
            }
        }
    }

    /// <summary>Stands in for a paging service: it takes a page and keeps the first one for the program to print.</summary>
    public sealed class FakePager
    {
        private readonly TaskCompletionSource<string> _firstPage = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string> FirstPage => _firstPage.Task;

        public Task<bool> PageAsync(string endpoint, string text, CancellationToken ct)
        {
            _firstPage.TrySetResult($"{endpoint} {text}");
            return Task.FromResult(true);
        }
    }
}
