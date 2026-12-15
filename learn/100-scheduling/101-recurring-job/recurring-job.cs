// How to run a job on a repeating schedule
// `[Schedule]` with a cron admits each due occurrence as a job on that cadence, with nothing to enqueue.
using Acta;
using Acta.Learn.Recurring;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("recurring-job")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<RecurringJobJobs>();
});

// No enqueue: the deploy registers the [Schedule] below, and the engine runs each occurrence on its cron cadence.
await builder.Build().RunAsync();

namespace Acta.Learn.Recurring
{
    public sealed class PurgeStaleSessionsJob
    {
        // learn: Put a schedule on the job
        // `[Schedule]` takes a name and a cron (six fields when seconds are included, five otherwise), read in UTC unless `TimeZoneId`
        // says otherwise. By default each firing is its own root job (`PerOccurrence`) with its own retries, result, and retention;
        // `EventRecording = Failures` and `JobRetention = "1d"` bound what a schedule faster than once a minute keeps, or the build
        // warns. Nothing enqueues a scheduled job, so the handler takes no input.
        [Job("purge-stale-sessions", EventRecording = EventRecording.Failures, JobRetention = "1d")]
        [Schedule("every-15-seconds", "*/15 * * * * *")]
        // learn: end
        public async Task<int> Handle(JobContext ctx, CancellationToken ct)
        {
            await Task.Delay(100, ct);
            var purged = Random.Shared.Next(0, 25);
            Console.WriteLine(
                $"{DateTime.UtcNow:HH:mm:ss} UTC [{string.Join(", ", ctx.TriggeringSchedules.Select(s => s.ScheduleName))}] purged {purged} stale sessions"
            );
            return purged;
        }
    }
}
