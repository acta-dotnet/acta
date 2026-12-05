// How to ask the provider before repeating a step after a crash
// A step with a check asks the outside world whether its effect already happened before it runs its body again. The
// first run dies right after the bank charges the card, before Acta records the step; the next run asks the bank, finds
// the charge, and does not charge again.
using System.Diagnostics;
using System.Globalization;
using Acta;
using Acta.Labs;
using Acta.Learn.CheckStep;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

[assembly: JobNamespace("check-step")]

const string jobNamespace = "check-step";

// The program plays the app twice. Started plainly it is the app after the crash; before that it starts a copy of
// itself, "first-run", which enqueues the order and is killed right after the bank charges the card. Each run takes an
// order key of its own, so the experiment repeats on the same database and the same bank.
var firstRun = args is ["first-run", _, ..];
var orderKey = firstRun ? args[1] : $"order-{Guid.NewGuid().ToString("N")[..8]}";
var appArgs = firstRun ? args[2..] : args;

// Keep provider and configuration switches, but do not pass the lab's own to .NET's configuration parser.
var builder = Host.CreateApplicationBuilder(appArgs.Where(a => a is not "--brief" and not "--pause" and not "--all-columns").ToArray());
var lab = new LearnLab(builder.Configuration, appArgs);

// The first run's bank kills the process right after it charges, before Acta can record the step.
var bank = new FakeBank(dieAfterCharge: firstRun);
builder.Services.AddSingleton(bank);
builder.Services.AddSingleton<FakeCarrier>();
builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<CheckStepJobs>();
    j.ConfigureOptions(o =>
    {
        // Lab-only timing: production should keep the documented, generous heartbeat margin. The
        // heartbeat is the only knob, and the lease (4s) and dead-worker window (7s) follow from it,
        // so a demo cannot land on a combination that reclaims a live worker's own jobs.
        o.HeartbeatInterval = TimeSpan.FromSeconds(1);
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

    foreach (var argument in (string[])["first-run", orderKey, .. args])
    {
        app.ArgumentList.Add(argument);
    }

    using var first = Process.Start(app)!;
    await first.WaitForExitAsync();

    // The first run is dead and this app's host has not started, so this is what the crash left at the bank.
    Console.WriteLine($"charges at the bank before recovery: {bank.Charges(orderKey)}");
}

using var host = builder.Build();
await host.StartAsync();
var jobs = host.Services.GetRequiredService<IJobs>();

if (firstRun)
{
    await jobs.EnqueueAsync(new ShipOrder(orderKey, 125.00m), o => o.IdempotencyKey(orderKey));
    await host.WaitForShutdownAsync();
    return;
}

var order = JobLookup.ByIdempotencyKey(jobNamespace, orderKey);
Console.WriteLine(
    "Waiting for recovery: on SQLite this host's start releases the killed process's job at once; on a server database the heartbeat takes the pass once the short lab lease lapses..."
);

// The recovered job asks the bank, skips the charge, and suspends on its wait. Only then is the signal raised.
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
var left = await jobs.GetAsync(order, timeout.Token)
    ?? throw new InvalidOperationException("The first run ended before it enqueued the order.");
var status = left.Status;
while (status != JobStatusCode.Suspended && !status.IsFinished)
{
    await Task.Delay(100, timeout.Token);
    status = (await jobs.GetAsync(order, timeout.Token))!.Status;
}

if (status == JobStatusCode.Suspended)
{
    await jobs.RaiseSignalAsync(order, "packed", timeout.Token);
}

var outcome = await jobs.WaitAsync(order, ct: timeout.Token);
var shipped = await jobs.GetAsync(order);

await lab.ShowAsync(
    "After recovery: the check answered the charge step, and the carrier step ran",
    """
    SELECT step_name, step_status
    FROM steps_view
    WHERE job_id = @jobId
    ORDER BY step_name
    """,
    new { jobId = shipped!.JobId }
);

Console.WriteLine($"the same job, taken back: the bank was asked {bank.Asked} time and charged {bank.ChargedHere} times by this run");
Console.WriteLine($"charges at the bank after recovery: {bank.Charges(orderKey)}");
Console.WriteLine($"status={outcome.Status}");
await host.StopAsync();

namespace Acta.Learn.CheckStep
{
    public sealed record ShipOrder(string Key, decimal Amount);

    /// <summary>
    /// Stands in for the card provider. Its charges outlive the process in a file per order key, as a real provider's
    /// do, so the run after the crash can look them up.
    /// </summary>
    public sealed class FakeBank(bool dieAfterCharge)
    {
        private int _asked;
        private int _chargedHere;

        /// <summary>How often this process asked the bank for a charge it might already hold.</summary>
        public int Asked => _asked;

        /// <summary>How often this process charged a card.</summary>
        public int ChargedHere => _chargedHere;

        private static string Charged(string key) => Path.Combine(Path.GetTempPath(), $"acta-check-step-bank-{key}.log");

        public Task<string> ChargeAsync(string key, decimal amount, CancellationToken ct)
        {
            var chargeId = $"ch-{key}";
            File.AppendAllText(Charged(key), $"{chargeId}:{amount.ToString(CultureInfo.InvariantCulture)}{Environment.NewLine}");
            Interlocked.Increment(ref _chargedHere);
            if (dieAfterCharge)
            {
                Console.WriteLine("[first run] CARD CHARGED. The process dies before Acta can record the step");
                Console.Out.Flush();
                Process.GetCurrentProcess().Kill();
            }
            return Task.FromResult(chargeId);
        }

        public Task<string?> FindChargeAsync(string key, CancellationToken ct)
        {
            Interlocked.Increment(ref _asked);
            return Task.FromResult(File.Exists(Charged(key)) ? File.ReadLines(Charged(key)).First().Split(':')[0] : null);
        }

        public int Charges(string key) => File.Exists(Charged(key)) ? File.ReadLines(Charged(key)).Count() : 0;
    }

    public sealed class FakeCarrier
    {
        public Task BookAsync(ShipOrder order, CancellationToken ct)
        {
            Console.WriteLine("carrier booked");
            return Task.CompletedTask;
        }
    }

    public sealed class ShipOrderJob(FakeBank bank, FakeCarrier carrier)
    {
        [Job("ship-order", MaxAttempts = 3, Backoff = "0s")]
        public async Task<string> Handle(ShipOrder order, JobContext ctx, CancellationToken ct)
        {
            // learn: 1. Give the step a check
            // After a crash between the charge and its record, the check finds the charge by the order's key and the body does
            // not run.
            var chargeId = await ctx.RunStepWithCheckAsync(
                "charge-card",
                step => bank.ChargeAsync(order.Key, order.Amount, ct),
                check: step => bank.FindChargeAsync(order.Key, ct)
            );
            // learn: end

            // learn: 2. Keep the wait between steps
            // A wait inside a check step's body is refused: after it the check would find the charge and skip the rest of the body.
            await ctx.WaitSignalAsync("packed");
            // learn: end

            // learn: 3. Give each outside effect a step of its own
            // The booking is recorded apart from the charge, so a retry after it skips both, and a failure in it
            // repeats the booking alone.
            await ctx.RunStepAsync("book-carrier", step => carrier.BookAsync(order, ct));
            // learn: end

            return chargeId;
        }
    }
}
