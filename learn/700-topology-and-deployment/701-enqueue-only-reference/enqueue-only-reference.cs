// How to enqueue from a process that runs no worker
// A process that only enqueues registers nothing: a job's generated call carries its namespace and job name.
// `AddWorker<TManifest>()` is the process that executes them.
using Acta;
using Acta.Learn.EnqueueOnlyReference;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("enqueue-only-reference")]

// In production, these are two separate processes (see demos/ApiWorkerSplit).
// One process here so the how-to is self-contained and runnable without a second terminal.

// Worker host: owns the namespace - declares its jobs, runs the claim loop, executes them.
var workerBuilder = Host.CreateApplicationBuilder(args);
workerBuilder.Services.UseActa(j =>
{
    j.UseLocalDatabase(workerBuilder.Configuration);
    // learn: 3. Run the jobs in the worker process
    // `AddWorker` is the other side: the process that owns the namespace, claims its jobs, and executes them.
    j.AddWorker<EnqueueOnlyReferenceJobs>();
    // learn: end
});
using var workerHost = workerBuilder.Build();
await workerHost.StartAsync();

Console.WriteLine("Worker host started: owns the namespace, runs the claim loop.");

// Frontend host: no worker, so no claim loop and no handler runs here. This demo keeps both hosts in one assembly; a
// real frontend references only the shared manifest and contracts. Any process that can reach the same database can
// enqueue.
var frontendBuilder = Host.CreateApplicationBuilder(args);
frontendBuilder.Services.UseActa(j =>
{
    // learn: 1. Register Acta, and no worker, in the process that only enqueues
    // Nothing about the jobs is registered: with no `AddWorker` the process starts no claim loop and never runs a
    // handler.
    j.UseLocalDatabase(frontendBuilder.Configuration);
    // learn: end
});
using var frontendHost = frontendBuilder.Build();
await frontendHost.StartAsync();

Console.WriteLine("Frontend host started: no worker, so no handler runs here.");

var frontendJobs = frontendHost.Services.GetRequiredService<IJobs>();

// learn: 2. Enqueue with the job's generated call
// The call names the job and its namespace, so the enqueue needs no registration. The job is a row in the shared
// database; the worker process claims it from there.
var handle = await frontendJobs.EnqueueAsync(EnqueueOnlyReferenceJobs.WelcomeUser(new WelcomeUser("alice")));

// learn: end
Console.WriteLine($"Frontend enqueued job {handle.JobRef} (action={handle.Action})");

// WaitAsync returns as soon as the worker finishes the job; the frontend reads the same database.
Console.WriteLine("Waiting for worker to drain...");
await handle.WaitAsync();

var snapshot = await frontendJobs.GetAsync(handle);
Console.WriteLine($"Job status after worker drain: {snapshot!.Status}");

await frontendHost.StopAsync();
await workerHost.StopAsync();

namespace Acta.Learn.EnqueueOnlyReference
{
    public sealed record WelcomeUser(string Username);

    public static class WelcomeUserJob
    {
        [Job("welcome-user")]
        public static void Handle(WelcomeUser input) => Console.WriteLine($"[worker] executed welcome-user for {input.Username}");
    }
}
