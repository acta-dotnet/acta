// How to drop a job that is past its deadline
// A `Deadline` is the whole job's budget, measured from its creation. Under the default, strict behaviour an overdue
// job is cancelled before its handler runs.
using Acta;
using Acta.Learn.DeadlineStrict;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

[assembly: JobNamespace("deadline-strict")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<DeadlineStrictJobs>();
});

// Quiet the framework's failure logging; the job is cancelled on purpose.
builder.Logging.AddFilter("Acta", LogLevel.Error);

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

// The deadline is 2s after creation, but ScheduleAsync holds the first execution for 4s, so by the time the
// worker can claim it the job is already overdue. A Strict deadline cancels it at admission and the
// handler never runs. The 4s delay and the deadline both count on the database clock.
var handle = await jobs.ScheduleAsync(new GenerateReport("q3"), TimeSpan.FromSeconds(4));
Console.WriteLine($"[{DateTime.UtcNow:HH:mm:ss}] enqueued; 2s deadline, but the first execution is held 4s.");

_ = await handle.WaitAsync();
var snapshot = await jobs.GetAsync(handle);

// Cancelled (the finishing event reason is JobDeadlineExceeded). FailureCount stays 0: a deadline
// cancel does not consume the retry budget.
Console.WriteLine($"[{DateTime.UtcNow:HH:mm:ss}] status={snapshot!.Status} failureCount={snapshot.FailureCount}");

await host.StopAsync();

namespace Acta.Learn.DeadlineStrict
{
    public sealed record GenerateReport(string Quarter);

    public static class GenerateReportJob
    {
        // learn: Give the job a deadline
        // Deadline is the whole-job budget measured from creation, stable across retries (unlike 304's
        // ExecutionTimeout, which caps a single attempt). Strict is the default: an overdue job is
        // cancelled at admission, and a retry that would land past the deadline is refused re-arm. To show an
        // overdue job the program holds the first execution past the deadline:
        // `jobs.ScheduleAsync(new GenerateReport("q3"), TimeSpan.FromSeconds(4))`.
        [Job("generate-report", Deadline = "2s")]
        // learn: end
        public static void Handle(GenerateReport input) =>
            Console.WriteLine($"building the {input.Quarter} report (never printed; the job was overdue before it ran)");
    }
}
