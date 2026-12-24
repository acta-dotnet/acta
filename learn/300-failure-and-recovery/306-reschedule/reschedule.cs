// How to check again later without spending a retry
// `RescheduleAsync` ends the execution and runs the handler again after a delay, without counting as a failure or
// spending a retry. `Backoff.DelayFor` makes the waits grow, up to a limit you set.
using Acta;
using Acta.Learn.Reschedule;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("reschedule")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<RescheduleJobs>();
});
builder.Services.AddSingleton<FakeReports>();

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

var poll = await jobs.EnqueueAsync(new PollResource("api.example.com/report"));
var outcome = await poll.WaitAsync();

Console.WriteLine(outcome.Status);

await host.StopAsync();

namespace Acta.Learn.Reschedule
{
    public sealed record PollResource(string Url);

    public sealed class PollResourceJob(FakeReports reports)
    {
        // learn: Write how the waits grow
        // The first wait is one second, each one after it is twice as long, and none is longer than a minute. It is the
        // same text `Backoff` on `[Job]` takes, and as there, each wait moves by up to 10% unless the text ends in
        // `~0%`.
        private static readonly Backoff Poll = Backoff.Parse("1s..1m x2");

        // learn: end

        [Job("poll-resource", MaxAttempts = 1)]
        public async Task Handle(PollResource input, JobContext ctx, CancellationToken ct)
        {
            if (!await reports.IsReadyAsync(input.Url, ct))
            {
                Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} {input.Url} is not ready on execution {ctx.ExecutionNumber}");
                // learn: Reschedule when the answer is not there yet
                // The handler stops here and runs again from its first line once the delay has passed. The execution
                // number goes up by one each time, so it picks the next wait on the curve, and nothing is counted by
                // hand. `RescheduleUntilAsync` takes an instant instead of a delay.
                await ctx.RescheduleAsync(Poll.DelayFor(ctx.ExecutionNumber), "resource not ready");
                // learn: end
            }

            Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} {input.Url} is ready on execution {ctx.ExecutionNumber}");
        }
    }

    /// <summary>Stands in for the outside service, whose report is ready the third time it is asked for.</summary>
    public sealed class FakeReports
    {
        private int _asked;

        public Task<bool> IsReadyAsync(string url, CancellationToken ct) => Task.FromResult(Interlocked.Increment(ref _asked) >= 3);
    }
}
