// How to refuse to repeat a side effect after a crash
// An at-most-once step refuses to run its body a second time after a crash. The handler is told that the outcome is
// unknown, and reconciles.
using System.Diagnostics;
using Acta;
using Acta.Labs;
using Acta.Learn.AtMostOnceStep;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

[assembly: JobNamespace("at-most-once-step")]

const string jobNamespace = "at-most-once-step";

// The program plays the app twice. Started plainly it is the app after the crash; before that it starts a copy of
// itself, "first-run", which enqueues the charge and is killed inside the at-most-once step. Each run takes an order
// id of its own, so the experiment repeats on the same database.
var firstRun = args is ["first-run", _, ..];
var orderId = firstRun ? args[1] : $"order-{Guid.NewGuid().ToString("N")[..8]}";
var appArgs = firstRun ? args[2..] : args;
var orderKey = $"charge-card:{orderId}";

// Keep provider and configuration switches, but do not pass the lab's own to .NET's configuration parser.
var builder = Host.CreateApplicationBuilder(appArgs.Where(a => a is not "--brief" and not "--pause" and not "--all-columns").ToArray());
var lab = new LearnLab(builder.Configuration, appArgs);

builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<AtMostOnceStepJobs>();
    j.ConfigureOptions(o =>
    {
        // Lab-only timing: production should keep the documented, generous heartbeat margin. The
        // heartbeat is the only knob, and the lease (4s) and dead-worker window (7s) follow from it,
        // so a demo cannot land on a combination that reclaims a live worker's own jobs.
        o.Advanced.HeartbeatInterval = TimeSpan.FromSeconds(1);
    });
});

// The lost attempt is reported as a warning when it is taken back; the program prints what matters itself.
builder.Logging.AddFilter("Acta", LogLevel.Error);

if (!firstRun)
{
    var app = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
    if (Path.GetFileNameWithoutExtension(app.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
    {
        app.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
    }

    foreach (var argument in (string[])["first-run", orderId, .. args])
    {
        app.ArgumentList.Add(argument);
    }

    using var first = Process.Start(app)!;
    await first.WaitForExitAsync();

    // The first run is dead and this app's host has not started, so these rows are what the crash left.
    await lab.ShowAllAsync(
        "Explore the complete job record left by the killed process",
        """
        SELECT *
        FROM jobs_view
        WHERE idempotency_key = @orderKey
        """,
        new { orderKey }
    );
    await lab.ShowAsync(
        "After the process loss: execution ownership remains, and the step outcome is pending",
        """
        SELECT job_ref, job_status, execution_number, leased_by_worker_id, lease_expires_at_utc
        FROM jobs_view
        WHERE idempotency_key = @orderKey
        """,
        new { orderKey }
    );
    await lab.ShowAsync(
        "The durable start exists, but no completion was recorded",
        """
        SELECT s.step_name, s.step_status, s.failure_message
        FROM steps_view s
        JOIN jobs_view j ON j.job_id = s.job_id
        WHERE j.idempotency_key = @orderKey
        """,
        new { orderKey }
    );
}

using var host = builder.Build();
await host.StartAsync();
var jobs = host.Services.GetRequiredService<IJobs>();

if (firstRun)
{
    await jobs.EnqueueAsync(new ChargeCard(orderId, 125_00), o => o.IdempotencyKey(orderKey));
    await host.WaitForShutdownAsync();
    return;
}

Console.WriteLine(
    "Waiting for recovery: on SQLite this host's start releases the killed process's job at once; on a server database the heartbeat takes the pass once the short lab lease lapses..."
);

var charge = JobLookup.ByIdempotencyKey(jobNamespace, orderKey);
using var recoveryTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
var outcome = await jobs.WaitAsync(charge, ct: recoveryTimeout.Token);
var recovered = await jobs.GetAsync(charge);

await lab.ShowAsync(
    "On replay Acta refuses a second body invocation",
    """
    SELECT step_name, step_status, failure_message
    FROM steps_view
    WHERE job_id = @jobId
    """,
    new { jobId = recovered!.JobId }
);
await lab.ShowAsync(
    "Recovery and reconciliation remain in the event history",
    """
    SELECT event, execution_number, event_message, details_text
    FROM events_view
    WHERE entity = 'job' AND entity_id = @jobId
    ORDER BY event_id
    """,
    new { jobId = recovered.JobId }
);

var sideEffectFile = ChargeCardJob.SideEffectFile(recovered.JobRef);
var sideEffects = File.Exists(sideEffectFile) ? File.ReadAllLines(sideEffectFile).Length : 0;
Console.WriteLine($"External side-effect records: {sideEffects} (the charge body was not invoked again).");
Console.WriteLine($"status={outcome.Status}");
await host.StopAsync();

namespace Acta.Learn.AtMostOnceStep
{
    public sealed record ChargeCard(string OrderId, int AmountCents);

    public static class ChargeCardJob
    {
        public static string SideEffectFile(JobRef jobRef) =>
            Path.Combine(Path.GetTempPath(), $"acta-at-most-once-side-effects-{jobRef}.log");

        [Job("charge-card", MaxAttempts = 3, Backoff = "0s")]
        public static async Task Handle(ChargeCard input, JobContext ctx, CancellationToken ct)
        {
            try
            {
                // learn: 1. Mark the step at-most-once
                // The step's start is recorded before its body runs. When the process dies inside the body, the
                // replay does not call it again: the step throws `StepInterruptedException` instead. This body
                // kills its process every time it runs, so the app after the crash finishes only if it is never
                // called.
                await ctx.RunStepAsync(
                    "charge-card",
                    async step =>
                    {
                        // Simulated external system: this write cannot share Acta's SQL transaction.
                        await File.AppendAllTextAsync(
                            SideEffectFile(ctx.JobRef),
                            $"{input.OrderId}:{input.AmountCents}{Environment.NewLine}",
                            ct
                        );
                        Console.WriteLine("[first run] SIDE EFFECT COMMITTED. The process dies before Acta can record the step's outcome");
                        Console.Out.Flush();
                        Process.GetCurrentProcess().Kill();
                    },
                    atMostOnce: true
                );
                // learn: end
            }
            // learn: 2. Catch the interruption and reconcile
            // The side effect may or may not have happened. Ask the outside system, then decide.
            catch (StepInterruptedException interrupted)
            {
                var sideEffectFile = SideEffectFile(ctx.JobRef);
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
