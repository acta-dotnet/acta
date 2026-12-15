// How to give one job several schedules
// Several `[Schedule]` attributes on one job share one permanent job, and schedules that come due together fire it
// once.
using Acta;
using Acta.Labs;
using Acta.Learn.MultipleSchedules;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("multiple-schedules")]

var builder = Host.CreateApplicationBuilder(args);
var lab = new LearnLab(builder.Configuration, args);

builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<MultipleSchedulesJobs>();
});

using var host = builder.Build();
await host.StartAsync();

Console.WriteLine("Watching two schedule cursors drive one permanent job for 12 seconds...");
await Task.Delay(TimeSpan.FromSeconds(12));

await lab.ShowAllAsync(
    "Explore the complete reusable job record",
    """
    SELECT *
    FROM jobs_view
    WHERE namespace_name = @jobNamespace AND definition_name = @jobName
    """,
    new { jobNamespace = "multiple-schedules", jobName = "report" }
);
await lab.ShowAsync(
    "One permanent job identity, several executions",
    """
    SELECT job_id, job_ref, definition_name, job_status, execution_number
    FROM jobs_view
    WHERE namespace_name = @jobNamespace AND definition_name = @jobName
    """,
    new { jobNamespace = "multiple-schedules", jobName = "report" }
);
await lab.ShowAsync(
    "Two independently moving schedule cursors",
    """
    SELECT schedule_name, schedule_status, expression, next_occurrence_at_utc
    FROM schedules_view
    WHERE namespace_name = @jobNamespace AND definition_name = @jobName
    ORDER BY schedule_name
    """,
    new { jobNamespace = "multiple-schedules", jobName = "report" }
);
await lab.ShowAsync(
    "Occurrence history is append-only events, not new job identities",
    """
    SELECT event, execution_number, created_at_utc
    FROM events_view
    WHERE namespace_name = @jobNamespace AND definition_name = @jobName
    ORDER BY event_id
    """,
    new { jobNamespace = "multiple-schedules", jobName = "report" }
);

await host.StopAsync();

namespace Acta.Learn.MultipleSchedules
{
    public sealed class ReportJob
    {
        [Job("report", ScheduledDelivery = ScheduledDelivery.Permanent, EventRecording = EventRecording.Audit)]
        // learn: 1. Put several schedules on the one job
        // Several [Schedule]s share one permanent job; schedules due at the same instant coalesce
        // into ONE execution, and ctx.TriggeringSchedules reports which fired.
        [Schedule("fast", "PT10S")]
        [Schedule("faster", "PT5S")]
        // learn: end
        public Task Handle(JobContext ctx)
        {
            // learn: 2. Read which schedules fired this execution
            // `ctx.TriggeringSchedules` lists the schedules this firing answers: one when a single schedule fell due,
            // several when they fell due together.
            Console.WriteLine(
                $"{DateTime.UtcNow:HH:mm:ss} UTC fired by [{string.Join(", ", ctx.TriggeringSchedules.Select(s => s.ScheduleName))}]"
            );
            // learn: end
            return Task.CompletedTask;
        }
    }
}
