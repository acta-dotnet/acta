// How to charge a card once with the step's idempotency key
// Every step body is handed the step, whose idempotency key stays the same across a retry, a crash, a reclaim, and a
// restart. A payment provider that keeps each result under its key then charges once. The first run is killed after the
// provider took the charge and before Acta recorded the step; the restarted app sends the same key, and the provider
// answers with the charge it kept.
using System.Diagnostics;
using System.Globalization;
using Acta;
using Acta.Learn.StepIdempotencyKey;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

const string jobNamespace = "step-idempotency-key";

// The program plays the app twice. Started plainly it is the restarted app; before that it starts a copy of itself,
// "first-run", which enqueues the order's charge and is killed right after the provider took it.
var firstRun = args is ["first-run", _];
var orderId = firstRun ? args[1] : $"order-{Guid.NewGuid().ToString("N")[..8]}";

var builder = Host.CreateApplicationBuilder(firstRun ? [] : args);
var provider = LocalDatabase.ResolveProvider(builder.Configuration);
if (!LocalDatabase.IsSqlite(provider))
{
    Console.WriteLine("This how-to restarts its app on SQLite, where the restarted app takes the killed run's job back at once.");
    Console.WriteLine("Unset ACTA_LOCAL_PROVIDER (or set it to sqlite) and run again.");
    return;
}

builder.Services.AddSingleton(new AppRun(firstRun));
builder.Services.AddSingleton<PaymentProvider>();
builder.Services.AddSingleton<Shop>();
builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.Run<StepIdempotencyKeyJobs>(jobNamespace);
});

// The lost attempt is reported as a warning when it is taken back; the program prints what matters itself.
builder.Logging.AddFilter("Acta", LogLevel.Error);

if (!firstRun)
{
    var app = Environment.ProcessPath!;
    var arguments = Path.GetFileNameWithoutExtension(app) == "dotnet" ? $"\"{Environment.GetCommandLineArgs()[0]}\" " : "";
    using var first = Process.Start(new ProcessStartInfo(app, $"{arguments}first-run {orderId}") { UseShellExecute = false })!;
    await first.WaitForExitAsync();
}

using var host = builder.Build();
await host.StartAsync();
var jobs = host.Services.GetRequiredService<IJobs>();

if (firstRun)
{
    await jobs.EnqueueAsync(new ChargeOrder(orderId, "cus_ada", 25_00), o => o.IdempotencyKey(orderId));
    await host.WaitForShutdownAsync();
    return;
}

var payments = host.Services.GetRequiredService<PaymentProvider>();
var shop = host.Services.GetRequiredService<Shop>();

// learn: 4. Read the key back and count the charges
// On SQLite the restarted app takes the killed run's job back at once, and the job's retry sends the key the first
// run sent. `ListStepsAsync` reads each step's key back, the one to look the charge up by at the provider.
var order = JobLookup.ByIdempotencyKey(jobNamespace, orderId);
await jobs.WaitAsync(order);
var steps = (await jobs.ListStepsAsync(new ListJobStepsQuery(order))).Items;
var chargeKey = steps.Single(s => s.Name == "charge-card").IdempotencyKey;
var charges = payments.ChargesFor(orderId);
Console.WriteLine($"the retry sent the first run's key: {charges.Single().Key == chargeKey}");
Console.WriteLine($"{orderId}: {charges.Count} charge at the provider, {await shop.PaymentRowsAsync(orderId)} payment row");

// learn: end

// Two months of the fee, each triggered by hand in place of the first of a month.
var operations = host.Services.GetRequiredService<IActaOperations>();
var monthly = new ScheduleLookup(jobNamespace, "charge-monthly-fee", "monthly");
var feeKeys = new List<string>();
for (var month = 1; month <= 2; month++)
{
    var fired = (await operations.Schedules.TriggerAsync(monthly, reasonMessage: $"month {month}")).JobRef!.Value;
    await jobs.WaitAsync(fired);
    feeKeys.Add((await jobs.ListStepsAsync(new ListJobStepsQuery(fired))).Items.Single().IdempotencyKey);
}
var fees = feeKeys.Sum(key => payments.ChargesUnder(key));
Console.WriteLine($"monthly fee: 2 firings, {fees} charges under {feeKeys.Distinct().Count()} keys");

await host.StopAsync();

namespace Acta.Learn.StepIdempotencyKey
{
    public sealed record ChargeOrder(string OrderId, string Customer, int AmountCents);

    public sealed record Charge(string Id, string Key, string Customer, int AmountCents, string Description);

    /// <summary>Which of the app's two runs this process is. The first one dies after the provider took the charge.</summary>
    public sealed record AppRun(bool First)
    {
        public string Name => First ? "first run" : "restarted";

        public void DieOnTheFirstRun(string why)
        {
            if (First)
            {
                Console.WriteLine($"[first run] {why}");
                Console.Out.Flush();
                Process.GetCurrentProcess().Kill();
            }
        }
    }

    public sealed class ChargeOrderJob(PaymentProvider payments, Shop shop, AppRun run)
    {
        // A crash spends an attempt, so the job keeps a retry for the restarted app.
        [Job("charge-order", MaxAttempts = 3)]
        public async Task Handle(ChargeOrder order, JobContext ctx, CancellationToken ct)
        {
            // learn: 1. Send the step's key with the charge
            // The body is handed the step. Its key is the same on every pass through this step's row, so the run after a
            // crash sends the key the first run sent, and the provider answers with the charge it kept. Every parameter
            // comes from the job's input, because a provider refuses other parameters under a key it holds. With Stripe
            // the same call is:
            // `await new PaymentIntentService().CreateAsync(options, new RequestOptions { IdempotencyKey = step.IdempotencyKey }, ct)`.
            var charge = await ctx.RunStepAsync(
                "charge-card",
                async (step, ct) =>
                {
                    Console.WriteLine($"[{run.Name}] charge-card sends key {step.IdempotencyKey}");
                    var taken = await payments.ChargeAsync(order.Customer, order.AmountCents, order.OrderId, step.IdempotencyKey, ct);
                    run.DieOnTheFirstRun("the provider took the charge; the process dies before Acta records the step");
                    return taken;
                },
                ct
            );

            // learn: end

            // learn: 2. Make the step's own write safe to repeat
            // The payment row keeps this step's key in a unique column, so a repeat of the step writes no second row.
            await ctx.RunStepAsync(
                "record-payment",
                (step, ct) => shop.RecordPaymentAsync(step.IdempotencyKey, order.OrderId, charge.Id, ct),
                ct
            );

            // learn: end

            Console.WriteLine($"[{run.Name}] {order.OrderId} paid with {charge.Id}");
        }
    }

    public sealed class MonthlyFeeJob(PaymentProvider payments)
    {
        // learn: 3. Charge each period in a job of its own
        // A per-occurrence schedule makes every firing a new job, and the step of a new job has a new key, so each month
        // is charged once, and a retry inside a month charges nothing more.
        [Job("charge-monthly-fee", ScheduledDelivery = ScheduledDeliveryCode.PerOccurrence)]
        [Schedule("monthly", Cron.Monthly)]
        public Task<Charge> Handle(JobContext ctx, CancellationToken ct) =>
            ctx.RunStepAsync(
                "charge-fee",
                (step, ct) => payments.ChargeAsync("cus_ada", 9_00, $"monthly fee, {ctx.JobRef.Bare}", step.IdempotencyKey, ct),
                ct
            );

        // learn: end
    }

    /// <summary>
    /// A stand-in for a payment provider that takes an idempotency key, with Stripe's rules: the result of a call is kept
    /// under its key, a decline included, and a repeat answers with it; a key it holds is refused with other parameters.
    /// A charge over the card's limit is declined. Its charges outlive the process in a file, as a real provider's do.
    /// </summary>
    public sealed class PaymentProvider
    {
        private const int CardLimitCents = 500_00;
        private static readonly string Charges = Path.Combine(Path.GetTempPath(), "acta-step-idempotency-key-provider.log");
        private readonly Lock _calls = new();

        public Task<Charge> ChargeAsync(string customer, int amountCents, string description, string idempotencyKey, CancellationToken ct)
        {
            lock (_calls)
            {
                if (Kept().FirstOrDefault(kept => kept.Charge.Key == idempotencyKey) is { Charge: not null } repeat)
                {
                    if (
                        (repeat.Charge.Customer, repeat.Charge.AmountCents, repeat.Charge.Description)
                        != (customer, amountCents, description)
                    )
                    {
                        throw new InvalidOperationException($"Key {idempotencyKey} was first used with other parameters.");
                    }

                    Console.WriteLine(
                        $"[provider] a repeat of key {idempotencyKey}: answered with what it kept, {repeat.Outcome} {repeat.Charge.Id}"
                    );
                    return repeat.Outcome == "declined"
                        ? throw new CardDeclinedException(repeat.Charge.Id)
                        : Task.FromResult(repeat.Charge);
                }

                var charge = new Charge($"ch_{Guid.NewGuid().ToString("N")[..12]}", idempotencyKey, customer, amountCents, description);
                var outcome = amountCents <= CardLimitCents ? "charged" : "declined";
                File.AppendAllLines(Charges, [string.Join('|', outcome, charge.Id, idempotencyKey, customer, amountCents, description)]);
                Console.WriteLine(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"[provider] {outcome} {amountCents / 100m:0.00} EUR for {description} as {charge.Id}"
                    )
                );
                return outcome == "declined" ? throw new CardDeclinedException(charge.Id) : Task.FromResult(charge);
            }
        }

        /// <summary>The charges taken for an order, as its description names it.</summary>
        public List<Charge> ChargesFor(string description) =>
            [.. Kept().Where(kept => kept.Outcome == "charged" && kept.Charge.Description == description).Select(kept => kept.Charge)];

        public int ChargesUnder(string idempotencyKey) =>
            Kept().Count(kept => kept.Outcome == "charged" && kept.Charge.Key == idempotencyKey);

        private static IEnumerable<(string Outcome, Charge Charge)> Kept() =>
            File.Exists(Charges)
                ? File.ReadLines(Charges)
                    .Select(line => line.Split('|'))
                    .Select(f => (f[0], new Charge(f[1], f[2], f[3], int.Parse(f[4], CultureInfo.InvariantCulture), f[5])))
                : [];
    }

    public sealed class CardDeclinedException(string chargeId) : Exception($"The card was declined ({chargeId}).");

    /// <summary>The shop's own database: a SQLite file of its own, beside Acta's.</summary>
    public sealed class Shop
    {
        private readonly string _database = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(Path.GetTempPath(), "acta-step-idempotency-key-shop.db"),
        }.ToString();

        public async Task RecordPaymentAsync(string idempotencyKey, string orderId, string chargeId, CancellationToken ct)
        {
            await using var connection = new SqliteConnection(_database);
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS payments (idempotency_key TEXT PRIMARY KEY, order_id TEXT NOT NULL, charge_id TEXT NOT NULL);
                INSERT INTO payments (idempotency_key, order_id, charge_id) VALUES ($key, $order, $charge)
                ON CONFLICT (idempotency_key) DO NOTHING;
                """;
            command.Parameters.AddWithValue("$key", idempotencyKey);
            command.Parameters.AddWithValue("$order", orderId);
            command.Parameters.AddWithValue("$charge", chargeId);
            await command.ExecuteNonQueryAsync(ct);
        }

        public async Task<long> PaymentRowsAsync(string orderId)
        {
            await using var connection = new SqliteConnection(_database);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM payments WHERE order_id = $order";
            command.Parameters.AddWithValue("$order", orderId);
            return (long)(await command.ExecuteScalarAsync())!;
        }
    }
}
