// How to limit how many times a job retries
// `MaxAttempts` on the job is its retry budget. When the last attempt fails, the job ends as `Failed`.
using Acta;
using Acta.Learn.MaxAttempts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("max-attempts")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<MaxAttemptsJobs>();
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

// learn: 2. Read how the job ended
// The handler always throws; Acta makes up to MaxAttempts attempts, then transitions the job to Failed. `WaitAsync`
// waits through every attempt and returns once the job has ended.
var handle = await jobs.EnqueueAsync(new FlakyWork("widget"));
_ = await handle.WaitAsync();
var snapshot = await jobs.GetAsync(handle);
Console.WriteLine($"status={snapshot!.Status} failureCount={snapshot.FailureCount}");

// learn: end

await host.StopAsync();

namespace Acta.Learn.MaxAttempts
{
    public sealed record FlakyWork(string Item);

    public static class FlakyWorkJob
    {
        // learn: 1. Set the retry budget on the job
        // MaxAttempts caps attempts, the first included; "0s" skips backoff. After the last attempt the job ends Failed.
        [Job("flaky-work", MaxAttempts = 3, Backoff = "0s")]
        public static Task Handle(FlakyWork input) => throw new InvalidOperationException($"Could not process {input.Item}.");
        // learn: end
    }
}
