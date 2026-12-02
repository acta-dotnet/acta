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

// learn: Tag the job when you enqueue it
// Tags are labels for filtering and grouping jobs in queries or a dashboard. Find them with
// `jobs.ListAsync(new ListJobsQuery(Tags: [new TagFilter("campaign", "spring")]))`.
var outcome = await jobs.EnqueueAsync(new SendWelcomeEmail("sam@example.com", "Sam"), o =>
    o.Tag("campaign", "spring").Tag("channel", "email")
);

// learn: end
Console.WriteLine($"Enqueued job {outcome.JobRef} with tags campaign=spring, channel=email.");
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
