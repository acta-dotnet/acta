// How to run a job every day at a set hour in your time zone
// A cron with `TimeZoneId` fires at the same local hour all year: `0 8 * * *` in `Europe/Berlin` is 08:00 in Berlin,
// in summer and in winter.
using Acta;
using Acta.Learn.TimezoneSchedule;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("timezone-schedule")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<TimezoneScheduleJobs>();
});

using var host = builder.Build();
await host.StartAsync();

var schedules = host.Services.GetRequiredService<IJobs>().Schedules;
var morning = await schedules.GetAsync(new ScheduleLookup("timezone-schedule", "daily-digest", "morning-berlin"));

Console.WriteLine($"morning-berlin is stored with the time zone {morning!.TimeZoneId}");
Console.WriteLine($"Its next 08:00 in Berlin is {morning.NextOccurrenceAtUtc:HH:mm} UTC: 07:00 in winter, 06:00 in summer.");
Console.WriteLine("The interval schedule fires every 15s so you see the job work. Ctrl+C to stop.");

await host.WaitForShutdownAsync();
await host.StopAsync();

namespace Acta.Learn.TimezoneSchedule
{
    public sealed class DailyDigestJob
    {
        [Job("daily-digest", EventRecording = EventRecording.Failures, JobRetention = "1d")]
        // learn: Write the hour as a cron and pin it to your time zone
        // The cron has five fields: minute, hour, day of month, month, day of week. `0 8 * * *` is 08:00 every day, and
        // without a time zone that hour is read as UTC.
        // TimeZoneId pins cron to wall-clock local time across DST switches (an IANA zone id or "UTC"; an
        // invalid or unresolvable id fails the build or deploy).
        [Schedule("morning-berlin", "0 8 * * *", TimeZoneId = "Europe/Berlin")]
        // learn: end
        // The second schedule is here so the program prints while you watch. Intervals are absolute gaps and take no timezone.
        [Schedule("demo-tick", "PT15S")]
        public Task Handle(JobContext ctx)
        {
            Console.WriteLine(
                $"{DateTime.UtcNow:HH:mm:ss} UTC fired by [{string.Join(", ", ctx.TriggeringSchedules.Select(s => s.ScheduleName))}]"
            );
            return Task.CompletedTask;
        }
    }
}
