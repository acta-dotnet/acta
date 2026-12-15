// How to run a job for past periods
// A backfill is one job for each missed period: the period is the job's input, and a key made from the period
// makes asking twice harmless.
using Acta;
using Acta.Learn.BackfillPastPeriods;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("backfill-past-periods")]

var builder = Host.CreateApplicationBuilder(args);

var ledger = new FakeLedger();
builder.Services.AddSingleton(ledger);
builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<BackfillPastPeriodsJobs>();
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

// The first week of November was never reconciled for one store. Each run of this program takes a store of its own,
// so a second run is a new backfill and not a repeat of the first.
var store = $"store-{Guid.NewGuid().ToString("N")[..6]}";
var missed = Enumerable.Range(1, 7).Select(day => new DateOnly(2026, 11, day)).ToList();

async Task<List<JobHandle>> BackfillAsync(string requestId)
{
    var asked = new List<JobHandle>();

    // learn: Enqueue one job for each period, under a key made from the period
    // The day is in the job's input, so each day is a job of its own to watch and retry. `PerDay` makes the key
    // from the store and the day and nothing about the request, so a second request for a day answers the job the
    // first one made. It is the key an everyday `PerDay("reconcile-day", store)` makes on that day.
    // The correlation key marks every job this request made, for whoever looks for them later. For thousands of
    // periods, send them in batches with `EnqueueJobsAsync`.
    foreach (var day in missed)
    {
        asked.Add(
            await jobs.EnqueueAsync(new ReconcileDay(store, day), o =>
                o.IdempotencyKey(IdempotencyKey.PerDay("reconcile-day", store, day)).CorrelationKey($"backfill:{requestId}")
            )
        );
    }

    // learn: end
    return asked;
}

var first = await BackfillAsync($"{store}-monday");
var second = await BackfillAsync($"{store}-tuesday");
foreach (var job in first)
{
    (await job.WaitAsync()).ThrowIfFailed();
}

Console.WriteLine($"First request made {first.Count(job => job.Action == EnqueueJobAction.Inserted)} jobs");
Console.WriteLine($"Second request made {second.Count(job => job.Action == EnqueueJobAction.Inserted)} jobs");
Console.WriteLine($"Reconciled {ledger.Days.Count} days, each once: {ledger.Days.Count == ledger.Days.Distinct().Count()}");

var found = await jobs.ListAsync(new ListJobsQuery(CorrelationKey: $"backfill:{store}-monday"));
Console.WriteLine($"Jobs found by the first request's correlation key: {found.Items.Count}");

await host.StopAsync();

namespace Acta.Learn.BackfillPastPeriods
{
    public sealed record ReconcileDay(string Store, DateOnly Day);

    public sealed class ReconcileDayJob(FakeLedger ledger)
    {
        [Job("reconcile-day")]
        public Task Handle(ReconcileDay period, CancellationToken ct)
        {
            ledger.Reconcile(period.Day);
            return Task.CompletedTask;
        }
    }

    /// <summary>Stands in for the ledger, and notes each day it was asked to reconcile.</summary>
    public sealed class FakeLedger
    {
        private readonly List<DateOnly> _days = [];

        public List<DateOnly> Days
        {
            get
            {
                lock (_days)
                {
                    return [.. _days];
                }
            }
        }

        public void Reconcile(DateOnly day)
        {
            lock (_days)
            {
                _days.Add(day);
            }
        }
    }
}
