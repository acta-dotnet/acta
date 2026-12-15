// How to keep a schedule inside office hours
// An availability calendar sets the hours when a schedule can run. You can edit weekday hours and holiday
// closures in the dashboard without redeploying your app.
using System.Globalization;
using Acta;
using Acta.Learn.OfficeHours;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("crm")]

// A family in sys is shared: every namespace binds it by its plain name.
var officeHours = new CalendarLookup("sys", "office-hours");
var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Ljubljana");
string Local(DateTime utc, string format) =>
    TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone).ToString(format, CultureInfo.InvariantCulture);

// Phase 1: a deploy step publishes the calendar before the jobs that name it start. An enqueue-only host (no AddWorker)
// still bootstraps the schema, and the operations need no worker.
long current;
{
    var seed = Host.CreateApplicationBuilder(args);
    seed.Services.AddActa(j => j.UseLocalDatabase(seed.Configuration));
    using var seedHost = seed.Build();
    await seedHost.StartAsync();

    var calendars = seedHost.Services.GetRequiredService<IJobs>().Calendars;

    // learn: 2. Preview the draft, then publish it
    // This example publishes the first version in C#. The preview starts on the Friday before a public holiday.
    // It returns the next open windows in UTC, and `Local` displays them in Ljubljana time.
    var draft = await calendars.SaveDraftAsync(officeHours, CalendarRole.Availability, Definitions.OfficeHours);
    var friday = new DateTimeOffset(2027, 10, 29, 0, 0, 0, TimeSpan.Zero);
    var preview = (await calendars.PreviewAsync(officeHours, draft.Version!.Value, friday, count: 5, timeZoneId: "Europe/Ljubljana"))!;
    foreach (var window in preview.Windows)
    {
        Console.WriteLine($"open {Local(window.StartUtc, "ddd yyyy-MM-dd HH:mm")} to {Local(window.EndUtc!.Value, "HH:mm")}");
    }

    await calendars.PublishAsync(officeHours, draft.Version.Value, reasonMessage: "Office hours");
    // learn: end
    current = draft.Version.Value;

    await seedHost.StopAsync();
}

// Phase 2: the start deploys sync-crm, whose schedule names office-hours. The deploy checks that the family has a
// published version.
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<CrmJobs>();
});

using var host = builder.Build();
await host.StartAsync();

// The cron ticks every quarter of an hour, day and night; the schedule's next occurrence is the first tick inside a
// window.
var jobs = host.Services.GetRequiredService<IJobs>();
var schedule = (await jobs.Schedules.GetAsync(new ScheduleLookup("crm", "sync-crm", "quarter-hourly")))!;
var next = schedule.NextOccurrenceAtUtc!.Value;
var from = new DateTimeOffset(next, TimeSpan.Zero);
var open = (await jobs.Calendars.PreviewAsync(officeHours, current, from, count: 1, timeZoneId: "Europe/Ljubljana"))!.Windows[0];
Console.WriteLine($"Next firing {Local(next, "ddd yyyy-MM-dd HH:mm")}; inside office hours: {open.StartUtc <= next && next < open.EndUtc}");

await host.StopAsync();

namespace Acta.Learn.OfficeHours
{
    public static class Definitions
    {
        // learn: 1. Write the hours as a calendar definition
        // A `weekly-availability` calendar sets hours by weekday. With `"timeZone": "schedule"`, each schedule
        // reads them in its own time zone. Here `dateOverrides` closes the Friday before the holiday at noon,
        // and `[]` closes the holiday itself. [See the dashboard's Week editor](/assets/learn-office-hours.webp)
        // with Friday's usual closing time changed to 16:00.
        public const string OfficeHours = """
            {
              "kind": "weekly-availability",
              "timeZone": "schedule",
              "weekly": [
                { "days": ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday"], "windows": [["09:00", "12:00"], ["13:00", "17:00"]] }
              ],
              "dateOverrides": { "2027-10-29": [["09:00", "12:00"]], "2027-11-01": [] }
            }
            """;
        // learn: end
    }

    public sealed class SyncCrmJob
    {
        [Job("sync-crm")]
        // learn: 3. Name the calendar on the schedule
        // `Availability` names the calendar. Acta reads its hours in `TimeZoneId` and skips ticks outside them.
        // Schedules keep using the current hours while you edit a draft. When you publish it, Acta recalculates
        // the next firing for each schedule that uses the calendar.
        [Schedule("quarter-hourly", "*/15 * * * *", Availability = "office-hours", TimeZoneId = "Europe/Ljubljana")]
        // learn: end
        public Task Handle(CancellationToken ct)
        {
            Console.WriteLine($"{DateTime.UtcNow:HH:mm:ss} UTC synced the CRM");
            return Task.CompletedTask;
        }
    }
}
