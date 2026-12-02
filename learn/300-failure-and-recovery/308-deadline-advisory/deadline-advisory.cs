// How to run an overdue job in a reduced mode
// With `DeadlineBehavior = Advisory` an overdue job still runs. The handler reads `IsOverdue` and chooses a reduced
// path.
using Acta;
using Acta.Learn.DeadlineAdvisory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("deadline-advisory")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<DeadlineAdvisoryJobs>();
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

// Same timing as 307 (2s deadline, first run held 4s), so the job is overdue when the handler starts.
// An Advisory deadline never auto-terminates: the handler runs anyway and decides what to do.
var handle = await jobs.ScheduleAsync(new GenerateReport("q3"), TimeSpan.FromSeconds(4));
Console.WriteLine($"[{DateTime.UtcNow:HH:mm:ss}] enqueued; 2s deadline, but the first run is held 4s.");

GetJobResponse? snapshot;
do
{
    await Task.Delay(500);
    snapshot = await jobs.GetAsync(handle);
} while (snapshot is null or { Status: not (JobStatusCode.Succeeded or JobStatusCode.Failed or JobStatusCode.Cancelled) });

// Done: the handler ran past the deadline and chose the reduced path itself.
Console.WriteLine($"[{DateTime.UtcNow:HH:mm:ss}] status={snapshot.Status}");

await host.StopAsync();

namespace Acta.Learn.DeadlineAdvisory
{
    public sealed record GenerateReport(string Quarter);

    public static class GenerateReportJob
    {
        // learn: 1. Make the deadline advisory
        // Advisory makes the deadline informational: unlike Strict (307), the engine never cancels an
        // overdue job. The handler reads ctx.IsOverdue (and ctx.TimeUntilDeadline) and degrades on its
        // own; here it emits a quick summary instead of the expensive full report when it is late. To show an
        // overdue job the program holds the first run past the deadline, as 307 does.
        [Job("generate-report", Deadline = "2s", DeadlineBehavior = DeadlineBehaviorCode.Advisory)]
        // learn: end
        public static async Task Handle(GenerateReport input, JobContext ctx, CancellationToken ct)
        {
            // learn: 2. Ask whether the job is overdue, and do less when it is
            if (ctx.IsOverdue)
            {
                Console.WriteLine($"[{ctx.JobRef}] running late by {ctx.TimeUntilDeadline}; emitting a quick {input.Quarter} summary.");
                return;
            }
            // learn: end

            Console.WriteLine($"[{ctx.JobRef}] on time; building the full {input.Quarter} report...");
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
            Console.WriteLine($"[{ctx.JobRef}] {input.Quarter} report done.");
        }
    }
}
