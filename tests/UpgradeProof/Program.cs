using System.Reflection;
using Acta;
using Acta.Sqlite;
using UpgradeProof;

[assembly: JobNamespace("upgrade")]

// One leg of the proof, over the ledger and the effects in one folder. run.ps1 runs "start" and "after" on the previous
// release and "finish" on the build under test.
var leg = args[0];
Effects.Folder = args[1];
Effects.HoldBodies = leg == "start";

var timeout = TimeSpan.FromMinutes(1);
var charge = JobLookup.ByIdempotencyKey("upgrade", "charge");
var quote = JobLookup.ByIdempotencyKey("upgrade", "quote");
var payout = JobLookup.ByIdempotencyKey("upgrade", "payout");
var failed = false;

var version = typeof(IJobs).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
Console.WriteLine($"{leg}: Acta {version}");

var deployment = await ActaHost.MigrateAsync(Configure);
var catalog = deployment.Namespaces.Single();
Console.WriteLine($"  migrations applied: {Listed(deployment.AppliedMigrations)}");

await using var acta = await ActaHost.StartAsync(Configure);
var jobs = acta.Jobs;

switch (leg)
{
    case "start":
        await jobs.EnqueueAsync(UpgradeJobs.ChargeOrder(), o => o.IdempotencyKey("charge"));
        await jobs.EnqueueAsync(UpgradeJobs.QuoteOrder(), o => o.IdempotencyKey("quote"));
        await jobs.EnqueueAsync(UpgradeJobs.PaySupplier(), o => o.IdempotencyKey("payout"));

        using (var deadline = new CancellationTokenSource(timeout))
        {
            while (
                Effects.Read("charge-card") is []
                || Effects.Read("send-wire") is []
                || (await jobs.GetStatusAsync(quote, deadline.Token))?.Status != JobStatus.Suspended
            )
            {
                await Task.Delay(50, deadline.Token);
            }
        }

        Console.WriteLine("  left in flight: two attempts inside a step's body, one job parked on a signal");
        // The process ends inside both bodies, as a killed worker does: nothing settles the attempts or frees their leases.
        Environment.Exit(0);
        break;

    case "finish":
        await jobs.RaiseSignalAsync(quote, "approval");
        var charged = await jobs.WaitAsync(charge, timeout);
        var quoted = await jobs.WaitAsync<Quote>(quote, timeout);
        var paid = await jobs.WaitAsync(payout, timeout);

        var keys = Effects.Read("charge-card");
        Check(
            $"an ordinary step that lost its attempt runs again under the same key: {Listed(keys)}",
            charged.Succeeded && keys.Length == 2 && keys[0] == keys[1]
        );
        var prices = Effects.Read("price-order");
        Check(
            $"a finished step's typed result is read back after the wait; runs of its body: {prices.Length}",
            quoted.TryGetValue(out var value) && prices.Length == 1 && value == new Quote(Guid.Parse(prices[0]), 129.90m)
        );
        var wire = (await jobs.ListStepsAsync(new ListJobStepsQuery(payout))).Items.Single();
        var wires = Effects.Read("send-wire");
        Check(
            $"a started at-most-once step is not run again: step {wire.Status}, job {paid.Status}; runs of its body: {wires.Length}",
            wire.Status == StepStatus.Interrupted && paid.Status == JobStatus.Failed && wires.Length == 1
        );
        Check(
            $"the deploy changes no stored definition; changed: {Listed(catalog.Changed)}; no longer declared: {Listed(catalog.Undeclared)}",
            catalog.Changed.Count == 0 && catalog.Undeclared.Count == 0
        );
        break;

    case "after":
        Check("the previous release's deploy leaves the newer catalog as it is", catalog.IsOlder);
        var again = await jobs.CallAsync(UpgradeJobs.ChargeOrder(), timeout);
        Check($"the previous release runs one more job: {again.Status}", again.Succeeded);
        break;

    default:
        throw new ArgumentException($"Unknown leg '{leg}'.");
}

return failed ? 1 : 0;

void Configure(IActaBuilder j)
{
    j.UseSqlite($"Data Source={Path.Combine(Effects.Folder, "ledger.db")}");
    j.ConfigureOptions(o =>
    {
        o.DeploymentVersion = version;
        // A lease lasts four heartbeats, so recovery takes the first leg's attempts over within seconds.
        o.Advanced.HeartbeatInterval = TimeSpan.FromSeconds(1);
    });
    j.AddWorker<UpgradeJobs>();
}

void Check(string claim, bool holds)
{
    Console.WriteLine($"  {(holds ? "ok    " : "FAILED")} {claim}");
    failed |= !holds;
}

static string Listed(IReadOnlyCollection<string> items) => items.Count == 0 ? "none" : string.Join(", ", items);

namespace UpgradeProof
{
    public sealed record Quote(Guid Id, decimal Total);

    public static class OrderJobs
    {
        [Job("charge-order")]
        public static Task ChargeAsync(JobContext ctx) =>
            ctx.RunStepAsync("charge-card", step => Effects.WriteAndHoldAsync("charge-card", step.IdempotencyKey));

        [Job("quote-order")]
        public static async Task<Quote> QuoteAsync(JobContext ctx)
        {
            var quote = await ctx.RunStepAsync("price-order", () =>
            {
                // A new id at every run, so a value read back cannot be one computed again.
                var priced = new Quote(Guid.NewGuid(), 129.90m);
                Effects.Write("price-order", priced.Id.ToString());
                return Task.FromResult(priced);
            });
            await ctx.WaitSignalAsync("approval");
            return quote;
        }

        [Job("pay-supplier")]
        public static Task PayAsync(JobContext ctx) =>
            ctx.RunStepAsync("send-wire", step => Effects.WriteAndHoldAsync("send-wire", step.IdempotencyKey), atMostOnce: true);

        /// <summary>States no misfire strategy, so its definition holds the default of the release that deployed it.</summary>
        [Job("close-books")]
        [Schedule("yearly", "0 0 1 1 *")]
        public static void CloseBooks() { }
    }

    /// <summary>What the step bodies did outside the ledger: a file for each step, with a line for each run of its body.</summary>
    public static class Effects
    {
        private static readonly Lock s_gate = new();

        public static string Folder { get; set; } = "";

        /// <summary>Whether a body that has written its line is held there, so that its attempt is lost with the process.</summary>
        public static bool HoldBodies { get; set; }

        public static async Task WriteAndHoldAsync(string step, string value)
        {
            Write(step, value);
            if (HoldBodies)
            {
                await Task.Delay(Timeout.Infinite);
            }
        }

        public static void Write(string step, string value)
        {
            lock (s_gate)
            {
                File.AppendAllLines(FileOf(step), [value]);
            }
        }

        public static string[] Read(string step)
        {
            lock (s_gate)
            {
                return File.Exists(FileOf(step)) ? File.ReadAllLines(FileOf(step)) : [];
            }
        }

        private static string FileOf(string step) => Path.Combine(Folder, $"{step}.txt");
    }
}
