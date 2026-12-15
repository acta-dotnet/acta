// How to stop cleanly when a job is cancelled
// A handler takes a `CancellationToken` and passes it to everything it awaits, so a cancel, a timeout, or a shutdown
// that outlasts the host's grace period ends it promptly.
using Acta;
using Acta.Learn.Cancellation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("cancellation-token")]

var builder = Host.CreateApplicationBuilder(args);

var progress = new ImportProgress();
builder.Services.AddSingleton(progress);
builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);

    // A worker passes a cancel on to a running handler at its next heartbeat, every 45 seconds unless set. One second
    // keeps this run short.
    j.ConfigureOptions(o => o.Advanced.HeartbeatInterval = TimeSpan.FromSeconds(1));
    j.AddWorker<CancellationTokenJobs>();
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

// A long import starts, and someone cancels it while its handler is in the middle of the batches.
var import = await jobs.EnqueueAsync(new SlowImport(Batches: 300));
await progress.FirstBatch.WaitAsync(TimeSpan.FromSeconds(20));
await import.CancelAsync("no longer needed");

var outcome = await import.WaitAsync();
Console.WriteLine($"The job ended {outcome.Status}");

// The job is Cancelled at once. Its handler hears of it at the worker's next heartbeat.
await progress.Stopped.WaitAsync(TimeSpan.FromSeconds(20));
await host.StopAsync();

namespace Acta.Learn.Cancellation
{
    public sealed record SlowImport(int Batches);

    public sealed class ImportJob(ImportProgress progress)
    {
        [Job("slow-import")]
        public async Task Handle(SlowImport input, CancellationToken ct)
        {
            var imported = 0;
            try
            {
                for (var batch = 1; batch <= input.Batches; batch++)
                {
                    // learn: Check the token between pieces of work, and pass it to what you await
                    // The token trips on a cancel from outside, at the `ExecutionTimeout`, on a lost lease, and on a
                    // shutdown once the host's `ShutdownTimeout` has passed. A handler that ignores it keeps running
                    // after the worker has been told to stop.
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(100, ct);
                    // learn: end
                    imported = batch;
                    progress.BatchDone();
                }
            }
            catch (OperationCanceledException)
            {
                Console.WriteLine($"The import stopped after batch {imported} of {input.Batches}: its token was cancelled");
                progress.HandlerStopped();
                throw;
            }
        }
    }

    /// <summary>Lets the program see that the import is under way before it cancels the job, and that it stopped after.</summary>
    public sealed class ImportProgress
    {
        private readonly TaskCompletionSource _firstBatch = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task FirstBatch => _firstBatch.Task;

        public Task Stopped => _stopped.Task;

        public void BatchDone() => _firstBatch.TrySetResult();

        public void HandlerStopped() => _stopped.TrySetResult();
    }
}
