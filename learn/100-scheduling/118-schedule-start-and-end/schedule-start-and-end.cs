// How to give a schedule a first and a last day
// A schedule for a campaign runs only inside the campaign. `StartAtUtc` and `EndBeforeUtc` bound its occurrences,
// and past the end it simply has none left.
using System.Globalization;
using Acta;
using Acta.Learn.ScheduleStartAndEnd;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("schedule-start-and-end")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<ScheduleStartAndEndJobs>();
});

using var host = builder.Build();
await host.StartAsync();

var schedules = host.Services.GetRequiredService<IJobs>().Schedules;

// learn: 2. See the occurrences a bounded schedule has left
// The anniversary is far ahead, so nothing fires yet. A preview asked for five answers the three the bounds
// allow: the mornings of the first, second and third of June. The fourth is the end, and the end is not included.
var anniversary = new ScheduleLookup("schedule-start-and-end", "remind-about-sale", "anniversary-2099");
var preview = await schedules.PreviewAsync(anniversary, count: 5);

// learn: end
Console.WriteLine(
    $"anniversary-2099 fires {preview!.NextOccurrencesUtc.Count} times: {string.Join(", ", preview.NextOccurrencesUtc.Select(at => at.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)))}"
);

// The summer sale ended years ago. Its schedule is still declared, and has nothing left to fire.
var summerSale = await schedules.GetAsync(new ScheduleLookup("schedule-start-and-end", "remind-about-sale", "summer-sale-2020"));
Console.WriteLine($"summer-sale-2020 has no next occurrence: {summerSale!.NextOccurrenceAtUtc is null}");

await host.StopAsync();

namespace Acta.Learn.ScheduleStartAndEnd
{
    public sealed class RemindAboutSaleJob
    {
        // learn: 1. Bound the schedule to its campaign
        // Both are instants in UTC, written exactly as `yyyy-MM-ddTHH:mm:ssZ`; any other form stops the build. The first occurrence is the first the expression produces at
        // or after the start, and the last is the last one before the end.
        [Job("remind-about-sale")]
        [Schedule("summer-sale-2020", "0 9 * * *", StartAtUtc = "2020-06-01T00:00:00Z", EndBeforeUtc = "2020-06-15T00:00:00Z")]
        [Schedule("anniversary-2099", "0 9 * * *", StartAtUtc = "2099-06-01T00:00:00Z", EndBeforeUtc = "2099-06-04T00:00:00Z")]
        public Task Handle(CancellationToken ct) => Task.CompletedTask;
        // learn: end
    }
}
