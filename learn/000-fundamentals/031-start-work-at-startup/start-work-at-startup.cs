// How to start work when the app starts
// A hosted service enqueues the job as the app starts. A key for the day makes every later start that day answer
// the first one's job, so a restart, or ten instances starting together, import the catalogue once.
using Acta;
using Acta.Learn.StartWorkAtStartup;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("start-work-at-startup")]

// The app starts twice, as it does over a restart, and each start prints what its enqueue answered.
await StartAndStopAsync();
await StartAndStopAsync();

// One life of the app: it starts, the day's import finishes, and it stops.
async Task StartAndStopAsync()
{
    var builder = Host.CreateApplicationBuilder(args);

    builder.Services.AddActa(j =>
    {
        j.UseLocalDatabase(builder.Configuration);
        j.AddWorker<StartWorkAtStartupJobs>();
    });

    // learn: 2. Register it after Acta
    // Hosted services start in the order they were added. Acta's own come with `AddActa`, so by the time this one
    // runs, the database has been checked and the job is known.
    builder.Services.AddHostedService<ImportAtStartup>();
    // learn: end

    using var host = builder.Build();
    await host.StartAsync();

    var today = JobLookup.ByIdempotencyKey("start-work-at-startup", IdempotencyKey.PerDay("import-catalogue", "startup"));
    (await host.Services.GetRequiredService<IJobs>().WaitAsync(today)).ThrowIfFailed();
    await host.StopAsync();
}

namespace Acta.Learn.StartWorkAtStartup
{
    // learn: 1. Enqueue from a hosted service, under a key for the day
    // `PerDay` puts the day, in UTC, into the key. The first start of the day makes the job, and every other start
    // that day gets that job back. Tomorrow's first start makes a new one.
    public sealed class ImportAtStartup(IJobs jobs) : IHostedService
    {
        public async Task StartAsync(CancellationToken ct)
        {
            var job = await jobs.EnqueueAsync(
                StartWorkAtStartupJobs.ImportCatalogue(),
                o => o.IdempotencyKey(IdempotencyKey.PerDay("import-catalogue", "startup")),
                ct
            );
            Console.WriteLine($"This start asked for the import: {job.Action}");
        }

        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    }

    // learn: end

    public static class ImportCatalogueJob
    {
        [Job("import-catalogue")]
        public static void Handle() => Console.WriteLine("Imported the catalogue");
    }
}
