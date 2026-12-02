// How to compensate when the last attempt fails
// A failing step retries through its job, and a `catch` on `EndsJob` compensates before the failure ends the job.
using Acta;
using Acta.Learn.StepRetry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

[assembly: JobNamespace("step-retry")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<StepRetryJobs>();
});

// The steps fail on purpose to show the retries; quiet the framework retry logging.
builder.Logging.AddFilter("Acta", LogLevel.Error);

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

// Ljubljana's forecast arrives on the third attempt; Atlantis's never does, so its last attempt compensates.
await jobs.EnqueueAsync(new FetchForecast("Ljubljana"));
await jobs.EnqueueAsync(new FetchForecast("Atlantis"));
Console.WriteLine("Enqueued. Worker is running - press Ctrl+C to stop.");

await host.WaitForShutdownAsync();
await host.StopAsync();

namespace Acta.Learn.StepRetry
{
    public sealed record FetchForecast(string City);

    public sealed class FetchForecastJob
    {
        // learn: 1. Give the job its retry budget
        // A step retries through its job: a body that throws fails the attempt, MaxAttempts and Backoff retry it,
        // and the retry replays the steps that already succeeded, so the slot is reserved once.
        [Job("fetch-forecast", MaxAttempts = 3, Backoff = "1s")]
        // learn: end
        public async Task Handle(FetchForecast input, JobContext ctx, CancellationToken ct)
        {
            await ctx.RunStepAsync("reserve-slot", async step =>
            {
                await Task.Delay(50, ct);
                Console.WriteLine($"[{input.City}] report slot reserved");
            });

            try
            {
                await ctx.RunStepAsync("call-weather-api", async step =>
                {
                    Console.WriteLine($"[{input.City}] calling weather API (attempt {ctx.ExecutionNumber})");
                    await Task.Delay(50, ct);
                    if (input.City == "Atlantis" || ctx.ExecutionNumber < 3)
                    {
                        throw new InvalidOperationException("weather API timeout");
                    }
                    Console.WriteLine($"[{input.City}] forecast: 18C, light rain");
                });
            }
            // learn: 2. Compensate in a catch that fires only when the failure ends the job
            // EndsJob is true when this failure ends the job: on the last attempt, or on any attempt for one that is not retried.
            catch (Exception ex) when (ctx.EndsJob(ex))
            {
                // This failure ends the job, so give the slot back first. Best effort: a crash on the last attempt
                // skips this block, which is why the release is a step of its own and safe to repeat.
                await ctx.RunStepAsync("release-slot", async step =>
                {
                    await Task.Delay(50, ct);
                    Console.WriteLine($"[{input.City}] report slot released; the job fails for good");
                });
                throw;
            }
            // learn: end

            Console.WriteLine($"[{input.City}] forecast stored");
        }
    }
}
