// How to enqueue many jobs in one round trip
// `EnqueueJobsAsync` writes a whole list of jobs in one round trip to the database and answers their outcomes in
// request order.
using System.Diagnostics;
using Acta;
using Acta.Learn.BatchEnqueue;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("batch-enqueue")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<BatchEnqueueJobs>();
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

// learn: Build the requests and enqueue them together
// `CreateRequest` takes what `EnqueueAsync` takes, an input or, as here, the job's generated call, and answers the
// request without writing it. `EnqueueJobsAsync` writes the whole batch in one round-trip; outcomes return in request
// order. Two requests with one idempotency key in the same batch throw before anything is written.
var requests = Enumerable.Range(1, 500).Select(_ => jobs.CreateRequest(BatchEnqueueJobs.Ping())).ToList();

var sw = Stopwatch.StartNew();
var outcomes = (await jobs.EnqueueJobsAsync(requests)).Jobs;

// learn: end
sw.Stop();
Console.WriteLine(
    $"Enqueued {outcomes.Count} jobs in one round-trip in {sw.ElapsedMilliseconds} ms (ids {outcomes[0].JobId}..{outcomes[^1].JobId})."
);
Console.WriteLine("Worker is running - press Ctrl+C to stop.");

await host.WaitForShutdownAsync();
await host.StopAsync();

namespace Acta.Learn.BatchEnqueue
{
    public static class PingJob
    {
        [Job("ping")]
        public static void Handle() { }
    }
}
