// How to run a schedule only in production
// A schedule names the environments it registers in. The same build then sends its digest every morning in
// production and every minute where it is being tested, and nowhere by accident.
using Acta;
using Acta.Learn.SchedulePerEnvironment;
using Acta.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

[assembly: JobNamespace("schedule-per-environment")]

Console.WriteLine($"Staging registers: {await SchedulesInAsync("Staging")}");
Console.WriteLine($"Production registers: {await SchedulesInAsync("Production")}");

// Starts the app as one environment would start it, on a database of that environment's own, and answers the
// schedules its start registered.
static async Task<string> SchedulesInAsync(string environment)
{
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = environment });
    builder.Logging.SetMinimumLevel(LogLevel.Warning);

    var file = Path.Combine(Path.GetTempPath(), $"acta-schedule-per-environment-{environment}.db");
    builder.Services.UseActa(j =>
    {
        j.UseSqlite($"Data Source={file}", db => db.MigrateOnStartup = true);
        // learn: 2. Tell Acta which environment this is
        // Acta reads `DOTNET_ENVIRONMENT`, then `ASPNETCORE_ENVIRONMENT`, and takes `Production` when neither is
        // set. This line binds it to the host's own answer, so the two can never disagree.
        j.ConfigureOptions(o => o.EnvironmentName = builder.Environment.EnvironmentName);
        // learn: end
        j.AddWorker<SchedulePerEnvironmentJobs>();
    });

    using var host = builder.Build();
    await host.StartAsync();

    var jobs = host.Services.GetRequiredService<IJobs>();
    var schedules = await jobs.Schedules.ListAsync(new ListSchedulesQuery("schedule-per-environment", "send-digest"));

    await host.StopAsync();
    return string.Join(", ", schedules.Items.Select(schedule => schedule.ScheduleName).Order());
}

namespace Acta.Learn.SchedulePerEnvironment
{
    public sealed class SendDigestJob
    {
        // learn: 1. Name the environments on each schedule
        // The names are matched without regard to case against the environment the app runs as. A schedule with no
        // list registers everywhere. The expression is code, so a cadence per environment is two schedules, each
        // with a name of its own.
        [Job("send-digest")]
        [Schedule("every-morning", "0 7 * * *", Environments = ["production"])]
        [Schedule("every-minute", "1m", Environments = ["staging", "development"])]
        public Task Handle(CancellationToken ct) => Task.CompletedTask;
        // learn: end
    }
}
