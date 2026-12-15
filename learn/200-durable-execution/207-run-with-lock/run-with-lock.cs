// How to let one job at a time touch a resource
// `RunWithLockAsync` holds a named lock around a piece of work, so jobs that name the same lock take turns.
using Acta;
using Acta.Learn.RunWithLock;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("run-with-lock")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<RunWithLockJobs>();
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

// Both jobs share a lock key, so they take turns.
var first = await jobs.EnqueueAsync(new UpdateInventory("sku-A"));
var second = await jobs.EnqueueAsync(new UpdateInventory("sku-B"));
(await first.WaitAsync()).ThrowIfFailed();
(await second.WaitAsync()).ThrowIfFailed();
Console.WriteLine($"Both jobs finished. Most jobs inside the lock at once: {UpdateInventoryJob.MostInside}");

await host.StopAsync();

namespace Acta.Learn.RunWithLock
{
    public sealed record UpdateInventory(string Sku);

    public sealed class UpdateInventoryJob
    {
        [Job("update-inventory")]
        public async Task Handle(UpdateInventory input, JobContext ctx, CancellationToken ct)
        {
            // learn: Run the work under a named lock
            // Named lock held for the action; same key serializes both concurrently-running jobs. To exclude the whole job instead, set ConcurrencyKey on enqueue (see 209-concurrency-key).
            // `UpdateAsync` is the work that must not overlap.
            await ctx.RunWithLockAsync("inventory", () => UpdateAsync(input.Sku, ct));
            // learn: end
        }

        private static readonly Lock Gate = new();
        private static int _inside;

        /// <summary>The most jobs this process saw inside the lock at the same moment.</summary>
        public static int MostInside { get; private set; }

        private static async Task UpdateAsync(string sku, CancellationToken ct)
        {
            lock (Gate)
            {
                MostInside = Math.Max(MostInside, ++_inside);
            }

            try
            {
                Console.WriteLine($"[{sku}] acquired lock, updating inventory...");
                await Task.Delay(1000, ct);
                Console.WriteLine($"[{sku}] done, releasing lock");
            }
            finally
            {
                lock (Gate)
                {
                    _inside--;
                }
            }
        }
    }
}
