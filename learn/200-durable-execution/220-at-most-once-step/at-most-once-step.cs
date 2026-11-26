// How to refuse to repeat a side effect after a crash
// An at-most-once step refuses to run its body a second time after a crash. The handler is told that the outcome is
// unknown, and reconciles.
using Acta;
using Acta.Labs;
using Acta.Learn.AtMostOnceStep;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

const string jobNamespace = "at-most-once-step";
var currentJobFile = Path.Combine(Path.GetTempPath(), "acta-at-most-once-current-job.txt");

var mode = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal))?.ToLowerInvariant();
if (mode is not ("crash" or "recover"))
{
    Console.WriteLine("Run this two-process experiment in order:");
    Console.WriteLine("  dotnet run --project learn/200-durable-execution/220-at-most-once-step -- crash");
    Console.WriteLine("  dotnet run --project learn/200-durable-execution/220-at-most-once-step -- recover");
    return;
}

// Keep provider/configuration switches, but do not pass the bare mode to .NET's configuration parser.
var hostArgs = args.Where(a =>
        !string.Equals(a, mode, StringComparison.OrdinalIgnoreCase) && a is not "--brief" and not "--pause" and not "--all-columns"
    )
    .ToArray();
var builder = Host.CreateApplicationBuilder(hostArgs);
var lab = new LearnLab(builder.Configuration, args);

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.Run<AtMostOnceStepJobs>(jobNamespace);
    j.ConfigureOptions(o =>
    {
        // Lab-only timing: production should keep the documented, generous heartbeat margin. The
        // heartbeat is the only knob, and the lease (4s) and dead-worker window (7s) follow from it,
        // so a demo cannot land on a combination that reclaims a live worker's own jobs.
        o.HeartbeatInterval = TimeSpan.FromSeconds(1);
    });
});

using var host = builder.Build();
await host.StartAsync();
var jobs = host.Services.GetRequiredService<IJobs>();

if (mode == "crash")
{
    var runId = Guid.CreateVersion7().ToString("N");
    var enqueued = await jobs.EnqueueAsync(new ChargeCard($"order-{runId}", 125_00), o =>
        o.IdempotencyKey(IdempotencyKey.ForDefinition("charge-card", $"charge-card-lab-{runId}")).Delayed(TimeSpan.FromSeconds(2))
    );
    File.WriteAllText(currentJobFile, enqueued.JobRef.Bare.ToString());
    Console.WriteLine($"Enqueued {enqueued.JobRef}. The process will terminate inside the at-most-once step.");
    Console.WriteLine("A non-zero exit is expected. Then run the recover command against the same database.");
    await host.WaitForShutdownAsync();
    return;
}

if (!File.Exists(currentJobFile) || !JobRef.TryParse(File.ReadAllText(currentJobFile).Trim(), out var currentJobRef))
{
    Console.WriteLine("No current crashed-job marker exists. Run the crash command first.");
    await host.StopAsync();
    return;
}
var crashed = await jobs.GetAsync(currentJobRef);
if (crashed is null)
{
    Console.WriteLine(
        $"The marker names {currentJobRef}, but that job is not in this database. Run crash and recover with the same provider."
    );
    await host.StopAsync();
    return;
}

await lab.ShowAllAsync(
    "Explore the complete job record left by the crashed process",
    """
    SELECT *
    FROM jobs_view
    WHERE job_id = @jobId
    """,
    new { jobId = crashed.JobId }
);
await lab.ShowAsync(
    "After the process loss: execution ownership remains, and the step outcome is pending",
    """
    SELECT job_ref, job_status, execution_number, leased_by_worker_id, lease_expires_at_utc
    FROM jobs_view
    WHERE job_id = @jobId
    """,
    new { jobId = crashed.JobId }
);
await lab.ShowAsync(
    "The durable start exists, but no completion was recorded",
    """
    SELECT step_name, step_status, failure_message
    FROM steps_view
    WHERE job_id = @jobId
    """,
    new { jobId = crashed.JobId }
);

Console.WriteLine(
    "Waiting for recovery: on SQLite this host's start releases the crashed process's job at once; on a server database the heartbeat takes the pass once the short lab lease lapses..."
);

using var recoveryTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
while (true)
{
    var snapshot = await jobs.GetAsync(crashed.JobRef, recoveryTimeout.Token);
    if (snapshot?.Status.IsFinished == true)
    {
        break;
    }
    await Task.Delay(100, recoveryTimeout.Token);
}

await lab.ShowAsync(
    "On replay Acta refuses a second body invocation",
    """
    SELECT step_name, step_status, failure_message
    FROM steps_view
    WHERE job_id = @jobId
    """,
    new { jobId = crashed.JobId }
);
await lab.ShowAsync(
    "Recovery and reconciliation remain in the event history",
    """
    SELECT event, execution_number, event_message, details_text
    FROM events_view
    WHERE entity = 'job' AND entity_id = @jobId
    ORDER BY event_id
    """,
    new { jobId = crashed.JobId }
);

var sideEffectFile = ChargeCardJob.SideEffectFile(crashed.JobRef);
var sideEffects = File.Exists(sideEffectFile) ? File.ReadAllLines(sideEffectFile).Length : 0;
Console.WriteLine($"External side-effect records: {sideEffects} (the charge body was not invoked again).");
await host.StopAsync();

namespace Acta.Learn.AtMostOnceStep
{
    public sealed record ChargeCard(string OrderId, int AmountCents);

    public static class ChargeCardJob
    {
        public static string SideEffectFile(JobRef jobRef) =>
            Path.Combine(Path.GetTempPath(), $"acta-at-most-once-side-effects-{jobRef.Bare}.log");

        [Job("charge-card", MaxAttempts = 3, Backoff = "0s")]
        public static async Task Handle(ChargeCard input, JobContext context, CancellationToken ct)
        {
            try
            {
                // learn: 1. Mark the step at-most-once
                // The step's start is recorded before its body runs. When the process dies inside the body, the
                // replay does not call it again: the step throws `StepInterruptedException` instead.
                await context.RunStepAsync(
                    "charge-card",
                    async step =>
                    {
                        // Simulated external system: this write cannot share Acta's SQL transaction.
                        await File.AppendAllTextAsync(
                            SideEffectFile(context.JobRef),
                            $"{input.OrderId}:{input.AmountCents}{Environment.NewLine}",
                            ct
                        );
                        Console.WriteLine("SIDE EFFECT COMMITTED. Terminating before Acta can record the step outcome...");
                        Console.Out.Flush();
                        Environment.FailFast("Intentional at-most-once lab crash after the external side effect.");
                    },
                    options => options.AtMostOnce()
                );
                // learn: end
            }
            // learn: 2. Catch the interruption and reconcile
            // The side effect may or may not have happened. Ask the outside system, then decide.
            catch (StepInterruptedException interrupted)
            {
                var sideEffectFile = SideEffectFile(context.JobRef);
                var matchingCharges = File.Exists(sideEffectFile)
                    ? File.ReadLines(sideEffectFile).Count(line => line.StartsWith(input.OrderId + ":", StringComparison.Ordinal))
                    : 0;
                Console.WriteLine($"{interrupted.StepName} is ambiguous; reconciliation found {matchingCharges} external charge(s).");
                Console.WriteLine("The handler owns this policy: compensate, confirm, alert, or continue.");
            }
            // learn: end
        }
    }
}
