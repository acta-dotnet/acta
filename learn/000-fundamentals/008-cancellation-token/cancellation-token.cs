// How to stop cleanly when a job is cancelled
// A handler takes a `CancellationToken` and passes it to everything it awaits, so a cancel, a timeout, or a shutdown
// that outlasts the host's grace period ends it promptly.
using Acta;
using Acta.Learn.Cancellation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("cancellation-token")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<CancellationTokenJobs>();
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

await jobs.EnqueueAsync(new SlowImport(3));
Console.WriteLine("Enqueued. Worker is running - press Ctrl+C to stop.");

await host.WaitForShutdownAsync();
await host.StopAsync();

namespace Acta.Learn.Cancellation
{
    public sealed record SlowImport(int Batches);

    public static class ImportJob
    {
        // Acta trips the CancellationToken on shutdown or lease loss; the handler must observe it.
        [Job("slow-import")]
        public static async Task Handle(SlowImport input, CancellationToken ct)
        {
            for (var batch = 1; batch <= input.Batches; batch++)
            {
                // learn: Check the token between pieces of work, and pass it to what you await
                // The token trips on an operator's cancel, at the `ExecutionTimeout`, on a lost lease, and on a shutdown
                // once the host's `ShutdownTimeout` has passed. A handler that ignores it keeps running after the
                // worker has been told to stop.
                ct.ThrowIfCancellationRequested();
                await Task.Delay(100, ct);
                // learn: end
                Console.WriteLine($"Imported batch {batch}/{input.Batches}");
            }
        }
    }
}
