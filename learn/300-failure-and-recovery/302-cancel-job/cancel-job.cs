// How to cancel a job from inside its handler
// `CancelAsync` in a handler ends the job as `Cancelled`: terminal, not a failure, so no retry and no alert follow.
using Acta;
using Acta.Learn.CancelJob;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("cancel-job")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<CancelJobJobs>();
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

var outcome = await jobs.EnqueueAsync(new ImportFeed("feed.example.com", SourceGone: true));
await Task.Delay(500);

var snapshot = await jobs.GetAsync(outcome);
Console.WriteLine($"status={snapshot!.Status}");

await host.StopAsync();

namespace Acta.Learn.CancelJob
{
    public sealed record ImportFeed(string Url, bool SourceGone);

    public sealed class ImportFeedJob
    {
        [Job("import-feed", MaxAttempts = 5)]
        public async Task Handle(ImportFeed feed, JobContext ctx)
        {
            if (feed.SourceGone)
            {
                // learn: Cancel the job where the work is no longer wanted
                // CancelAsync ends the job as Cancelled: terminal, not a failure, so no retry and no alert.
                await ctx.CancelAsync("source feed no longer exists");
                // learn: end
            }

            Console.WriteLine($"[{feed.Url}] imported");
        }
    }
}
