// How to fail a job for good, with no retry
// `FailAsync` ends the job as `Failed` at once, whatever its retry budget. A thrown exception would be retried.
using Acta;
using Acta.Learn.FailJob;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

[assembly: JobNamespace("fail-job")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<FailJobJobs>();
});

// Quiet the framework's failure logging; the job fails on purpose.
builder.Logging.AddFilter("Acta", LogLevel.Error);

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

var handle = await jobs.EnqueueAsync(new ProcessUpload("photo.jpg", Corrupt: true));
_ = await handle.WaitAsync();

var snapshot = await jobs.GetAsync(handle);
Console.WriteLine($"status={snapshot!.Status}, failureCount={snapshot.FailureCount}");

await host.StopAsync();

namespace Acta.Learn.FailJob
{
    public sealed record ProcessUpload(string FileName, bool Corrupt);

    public sealed class ProcessUploadJob
    {
        // FailAsync is terminal even with MaxAttempts = 5: it ends the job, it does not retry.
        [Job("process-upload", MaxAttempts = 5)]
        public async Task Handle(ProcessUpload upload, JobContext ctx)
        {
            if (upload.Corrupt)
            {
                // learn: End the job as failed where retrying cannot help
                // FailAsync ends the job as Failed now (no retry); a thrown exception retries to MaxAttempts.
                await ctx.FailAsync("file is corrupt and cannot be processed");
                // learn: end
            }

            Console.WriteLine($"[{upload.FileName}] file processed");
        }
    }
}
