// How to keep finished jobs for a set time
// A finished job is kept for 90 days and then deleted. One setting changes that for the whole app, and a job that
// should go sooner or stay longer says so itself.
using Acta;
using Acta.Learn.JobRetention;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("job-retention")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    // learn: 1. Set how long the app keeps a finished job
    // Without this line every finished job is kept 90 days. The time counts from the moment a job finishes. Events
    // are kept for this time too, whatever a single job says for itself, and alerts for this time at most: a job
    // that goes sooner takes its settled alerts with it.
    j.ConfigureOptions(o => o.Retention = TimeSpan.FromDays(30));
    // learn: end
    j.AddWorker<JobRetentionJobs>();
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

var newsletter = await jobs.EnqueueAsync(new SendNewsletter("december"));
var charge = await jobs.EnqueueAsync(new ChargeCard("o-17", 49.90m));
(await newsletter.WaitAsync()).ThrowIfFailed();
(await charge.WaitAsync()).ThrowIfFailed();

Console.WriteLine($"Kept when nothing is set: {new JobsOptions().Retention.TotalDays} days");
Console.WriteLine($"send-newsletter is kept {await KeptDaysAsync(newsletter)} days, the app's setting");
Console.WriteLine($"charge-card is kept {await KeptDaysAsync(charge)} days, its own");

await host.StopAsync();

// How long a finished job is kept: from its last change, when it finished, to the instant stored with it.
async Task<double> KeptDaysAsync(JobHandle handle)
{
    var job = await jobs.GetAsync(handle);
    return Math.Round((job!.RetentionUntilUtc!.Value - job.ModifiedAtUtc).TotalDays);
}

namespace Acta.Learn.JobRetention
{
    public sealed record SendNewsletter(string Issue);

    public sealed record ChargeCard(string OrderId, decimal Amount);

    public static class RetentionJobs
    {
        [Job("send-newsletter")]
        public static void Newsletter(SendNewsletter issue) { }

        // learn: 2. Let one job say otherwise
        // A payment is asked about long after a newsletter is forgotten. `JobRetention` on the job wins over the
        // app's setting for the job itself: a duration in days, hours, minutes or seconds, or `"never"`.
        [Job("charge-card", JobRetention = "365d")]
        public static void Charge(ChargeCard charge) { }
        // learn: end
    }
}
