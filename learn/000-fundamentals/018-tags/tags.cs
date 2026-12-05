// How to label jobs so you can find them
// Tags are name and value labels set on the enqueue, for filtering and grouping jobs in queries and in the dashboard.
using Acta;
using Acta.Learn.Tags;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("tags")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<TagsJobs>();
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

// learn: 1. Tag the job when you enqueue it
// A tag is a name and a value stored with the job, for filtering and grouping jobs in queries and on the dashboard.
var outcome = await jobs.EnqueueAsync(new SendWelcomeEmail("sam@example.com", "Sam"), o =>
    o.Tag("campaign", "spring").Tag("channel", "email")
);

// learn: end
Console.WriteLine($"Enqueued job {outcome.JobRef} with tags campaign=spring, channel=email.");

// learn: 2. Find the jobs that carry a tag
// A filter names the tag and the value to match. Several filters in one query must all match.
var spring = await jobs.ListAsync(new ListJobsQuery(Tags: [new TagFilter("campaign", "spring")]));

// learn: end
Console.WriteLine($"Found by campaign=spring: {spring.Items.Any(job => job.JobRef == outcome.JobRef)}");
Console.WriteLine("Worker is running - press Ctrl+C to stop.");

await host.WaitForShutdownAsync();
await host.StopAsync();

namespace Acta.Learn.Tags
{
    public sealed record SendWelcomeEmail(string Email, string Name);

    public static class WelcomeJob
    {
        [Job("send-welcome-email")]
        public static void Handle(SendWelcomeEmail input) => Console.WriteLine($"Sent welcome email to {input.Name} <{input.Email}>");
    }
}
