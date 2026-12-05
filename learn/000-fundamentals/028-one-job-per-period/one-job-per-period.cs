// How to allow one job per hour or per day
// An idempotency key that carries the hour or the day lets one job in for that period: `IdempotencyKey.PerHour` and
// `IdempotencyKey.PerDay`. A second enqueue inside the period answers the first one's job.
using Acta;
using Acta.Learn.OneJobPerPeriod;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("one-job-per-period")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<OneJobPerPeriodJobs>();
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

// An account for each run keeps a second run on the same local database from meeting the first run's jobs.
var account = $"acme-{DateTime.UtcNow:yyyyMMddHHmmssfff}";

// learn: 1. Make the key from the hour
// `PerHour` puts the hour its instant falls in, counted in UTC, into the key, so every enqueue for the same
// `account` inside that hour composes the same key. The everyday call leaves the instant out and reads the clock:
// `IdempotencyKey.PerHour("send-summary", account)`. This program names its instants, so it prints the same on any
// day: the first is ten to eleven.
var tenTo = new DateTimeOffset(2025, 6, 1, 10, 50, 0, TimeSpan.Zero);
var first = await jobs.EnqueueAsync(new SendSummary(account), o =>
    o.IdempotencyKey(IdempotencyKey.PerHour("send-summary", account, tenTo))
);

// learn: end

// learn: 2. Enqueue again inside the hour and get the first job back
// Five minutes later is the same hour and the same key. Nothing new is stored, and the answer is the first job.
var fiveTo = tenTo.AddMinutes(5);
var sameHour = await jobs.EnqueueAsync(new SendSummary(account), o =>
    o.IdempotencyKey(IdempotencyKey.PerHour("send-summary", account, fiveTo))
);

// learn: end
Console.WriteLine($"Same hour: {sameHour.Action}, the first job again: {sameHour.JobRef == first.JobRef}");

// learn: 3. Enqueue in the next hour and get a new job
// Ten past eleven is fifteen minutes on and another hour, so the key differs and a new job is made.
var tenPast = tenTo.AddMinutes(20);
var nextHour = await jobs.EnqueueAsync(new SendSummary(account), o =>
    o.IdempotencyKey(IdempotencyKey.PerHour("send-summary", account, tenPast))
);

// learn: end
Console.WriteLine($"Next hour: {nextHour.Action}");

// learn: 4. Make the key from the day
// `PerDay` does the same with the day, and reads today's date in UTC when the day is left out. For any other size,
// `PerTimeBucket` takes the size itself.
var sunday = new DateOnly(2025, 6, 1);
var daily = await jobs.EnqueueAsync(new SendSummary(account), o =>
    o.IdempotencyKey(IdempotencyKey.PerDay("send-summary", account, sunday))
);
var sameDay = await jobs.EnqueueAsync(new SendSummary(account), o =>
    o.IdempotencyKey(IdempotencyKey.PerDay("send-summary", account, sunday))
);
var nextDay = await jobs.EnqueueAsync(new SendSummary(account), o =>
    o.IdempotencyKey(IdempotencyKey.PerDay("send-summary", account, sunday.AddDays(1)))
);

// learn: end
Console.WriteLine($"Same day: {sameDay.Action}, the first job again: {sameDay.JobRef == daily.JobRef}");
Console.WriteLine($"Next day: {nextDay.Action}");

await host.StopAsync();

namespace Acta.Learn.OneJobPerPeriod
{
    public sealed record SendSummary(string Account);

    public static class SendSummaryJob
    {
        [Job("send-summary")]
        public static void Handle(SendSummary summary) { }
    }
}
