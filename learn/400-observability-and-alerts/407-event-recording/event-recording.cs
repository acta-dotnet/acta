// How to choose how many events a job records
// `EventRecording` on the job decides which events it writes. `Audit`, the default, records every event. `Failures`
// records the failed and orphaned attempts, the success that recovers from a failure, what an enabled alert profile
// reads, a caller's controls of the job, and a schedule's pauses and manual triggers.
using Acta;
using Acta.Learn.EventRecordingSample;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("event-recording")]

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<EventRecordingJobs>();
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

// Audit: emits an attempt event (job.execution-succeeded, -failed, ...) for every execution.
var auditJob = await jobs.EnqueueAsync(new AuditWork("report-a"));
(await auditJob.WaitAsync()).ThrowIfFailed();
var auditEvents = await jobs.Ledger.ListEventsAsync(new ListEventsQuery(Job: auditJob));
Console.WriteLine($"Audit level  -> event count: {auditEvents.Items.Count}");

// Failures: suppresses job.execution-succeeded for successful executions that follow no failure; failures emit.
var failuresJob = await jobs.EnqueueAsync(new FailuresWork("report-b"));
(await failuresJob.WaitAsync()).ThrowIfFailed();
var failuresEvents = await jobs.Ledger.ListEventsAsync(new ListEventsQuery(Job: failuresJob));
Console.WriteLine(
    $"Failures level -> event count: {failuresEvents.Items.Count} (expected 0: a successful execution emits nothing at Failures level)"
);

await host.StopAsync();

namespace Acta.Learn.EventRecordingSample
{
    public sealed record AuditWork(string Id);

    public sealed record FailuresWork(string Id);

    public static class AuditWorkJob
    {
        // Audit (default): a finished event is written for every execution.
        [Job("audit-work", EventRecording = EventRecording.Audit)]
        public static void Handle(AuditWork input) => Console.WriteLine($"[{input.Id}] running at Audit level");
    }

    public static class FailuresWorkJob
    {
        // learn: Record only failures for a job that runs often
        // Failures: a failure writes an event, and so does the success that answers one; an execution that
        // succeeds after no failure leaves none. Use it for high-frequency definitions to keep events lean.
        // The program also runs `audit-work` at the default level and counts the events of both.
        [Job("failures-work", EventRecording = EventRecording.Failures)]
        // learn: end
        public static void Handle(FailuresWork input) => Console.WriteLine($"[{input.Id}] running at Failures level");
    }
}
