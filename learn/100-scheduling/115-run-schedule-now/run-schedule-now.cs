// How to run a scheduled job now, and see when it runs next
// `jobs.Schedules` answers when a schedule fires next and fires it once, now, without moving its own times.
using Acta;
using Acta.Learn.RunScheduleNow;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("run-schedule-now")]

var builder = Host.CreateApplicationBuilder(args);

var books = new FakeBooks();
builder.Services.AddSingleton(books);
builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<RunScheduleNowJobs>();
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

// A schedule is named by its namespace, its job, and its own name.
var monthly = new ScheduleLookup("run-schedule-now", "close-books", "monthly");

// learn: 1. See when it fires next
// The job, `close-books`, is on the schedule `monthly`, the first of every month at two. `PreviewAsync` works out
// its next occurrences from now, in UTC, and changes nothing.
var preview = await jobs.Schedules.PreviewAsync(monthly, count: 3);

// learn: end
Console.WriteLine($"It fires next at {string.Join(", ", preview!.NextOccurrencesUtc.Select(at => at.ToString("yyyy-MM-dd HH:mm")))} UTC");

var before = await jobs.Schedules.GetAsync(monthly);

// learn: 2. Run it once, now
// `TriggerAsync` fires the schedule's job at once and answers which job that is. The reason is stored with the
// event the trigger writes.
var fired = await jobs.Schedules.TriggerAsync(monthly, reasonMessage: "books reopened for a late invoice");

// learn: end
await books.ClosedOnce.WaitAsync(TimeSpan.FromSeconds(20));
Console.WriteLine($"Triggered: {fired.Action}. The books were closed {books.Closed} time, without waiting for the first of the month.");

// learn: 3. Its own times did not move
// A trigger is one extra firing. The schedule is still due at the instant it was due at before the trigger.
var schedule = await jobs.Schedules.GetAsync(monthly);

// learn: end
Console.WriteLine($"Still due when it was before the trigger: {schedule!.NextOccurrenceAtUtc == before!.NextOccurrenceAtUtc}");

await host.StopAsync();

namespace Acta.Learn.RunScheduleNow
{
    /// <summary>Stands in for the accounting books the job closes, counted so the program can show the trigger fired it.</summary>
    public sealed class FakeBooks
    {
        private readonly TaskCompletionSource _closedOnce = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _closed;

        public int Closed => _closed;

        public Task ClosedOnce => _closedOnce.Task;

        public void Close()
        {
            Interlocked.Increment(ref _closed);
            _closedOnce.TrySetResult();
        }
    }

    public sealed class CloseBooksJob(FakeBooks books)
    {
        [Job("close-books")]
        [Schedule("monthly", "0 2 1 * *")]
        public void Handle() => books.Close();
    }
}
