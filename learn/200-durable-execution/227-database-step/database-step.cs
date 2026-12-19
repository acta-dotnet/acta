// How to save your own rows and a step in one transaction
// `ctx.RunDbStepAsync` hands its body a transaction on the database Acta uses and commits it together with the step's
// record, so a write no retry may repeat happens once. Here the first attempt throws inside the body and the second
// throws after the step, and three attempts take the tubs off the shelf one time and start one label job.
using System.Data.Common;
using Acta;
using Acta.Learn.DatabaseStep;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

[assembly: JobNamespace("database-step")]

var builder = Host.CreateApplicationBuilder(args);
var provider = LocalDatabase.ResolveProvider(builder.Configuration);
if (!LocalDatabase.IsSqlite(provider))
{
    Console.WriteLine("This how-to keeps its shelf table in the same SQLite file as Acta's tables.");
    Console.WriteLine("Unset ACTA_LOCAL_PROVIDER (or set it to sqlite) and run again.");
    return;
}

builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<DatabaseStepJobs>();
});

// Two attempts fail on purpose, and the program prints what matters itself.
builder.Logging.AddFilter("Acta", LogLevel.Error);

using var host = builder.Build();
await host.StartAsync();
var jobs = host.Services.GetRequiredService<IJobs>();

// The shelf is the application's own table in the database Acta uses, which is what lets one transaction cover both.
// Each run stocks a flavour of its own, so a second run against the same file counts its own shelf.
var flavour = $"pistachio-{Guid.NewGuid().ToString("N")[..8]}";
await using var connection = new SqliteConnection(LocalDatabase.ResolveConnectionString(builder.Configuration, provider));
await connection.OpenAsync();
await Shelf.StockAsync(connection, flavour, tubs: 10);

var pick = await jobs.EnqueueAsync(new PickOrder(flavour, 3));
(await jobs.WaitAsync(pick)).ThrowIfFailed();

// learn: 4. Count what three attempts stored
// The first attempt took its tubs and enqueued a label, and its rollback took both back. The second stored the tubs,
// the label job and the step's record in one commit. The third ran nothing of the body.
var labels = (await jobs.ListAsync(new ListJobsQuery(CorrelationKey: flavour))).Items;
(await jobs.WaitAsync(labels[0].JobRef)).ThrowIfFailed();
Console.WriteLine($"shelf: {await Shelf.CountAsync(connection, flavour)} tubs of 10, label jobs: {labels.Count}");

// learn: end

await host.StopAsync();

namespace Acta.Learn.DatabaseStep
{
    public sealed record PickOrder(string Flavour, int Tubs);

    public sealed record PrintLabel(string Flavour, int Tubs);

    public sealed class PickOrderJob(IJobs jobs)
    {
        // Two attempts fail on purpose, so the job keeps a third.
        [Job("pick-order", MaxAttempts = 3, Backoff = "0s")]
        public async Task Handle(PickOrder order, JobContext ctx, CancellationToken ct)
        {
            // learn: 1. Write your rows in a database step
            // The body writes on the step's transaction and never commits it. When the body returns, Acta writes the
            // step's record on that transaction and commits both, and a job enqueued with `step.Transaction` commits with
            // them. The first attempt throws after its writes: the rollback takes the tubs and the label job back, so the
            // second attempt finds ten tubs again.
            var left = await ctx.RunDbStepAsync("take-from-shelf", async step =>
            {
                var remaining = await Shelf.TakeAsync(step.Connection, step.Transaction, order.Flavour, order.Tubs, ct);
                var label = new PrintLabel(order.Flavour, order.Tubs);
                await jobs.EnqueueAsync(step.Transaction, label, o => o.CorrelationKey(order.Flavour), ct);
                Console.WriteLine($"[attempt {ctx.ExecutionNumber}] the body took {order.Tubs} tubs, {remaining} left");
                if (ctx.ExecutionNumber == 1)
                {
                    throw new InvalidOperationException("The scale jammed inside the body.");
                }

                return remaining;
            });

            // learn: end

            // learn: 3. A failure after the step does not repeat it
            // The second attempt fails after the step has committed. The third finds the step's record, so
            // `RunDbStepAsync` answers the stored result and the body does not run: no more tubs leave the shelf.
            if (ctx.ExecutionNumber == 2)
            {
                throw new InvalidOperationException("The courier's API timed out after the step.");
            }

            Console.WriteLine($"[attempt {ctx.ExecutionNumber}] the step answered {left} left from its record");

            // learn: end
        }
    }

    public static class PrintLabelJob
    {
        [Job("print-label")]
        public static void Handle(PrintLabel label) => Console.WriteLine($"label printed: {label.Tubs} tubs of {label.Flavour}");
    }

    /// <summary>The shop's shelf: the application's own table, in the database Acta uses.</summary>
    public static class Shelf
    {
        // learn: 2. Give every command the step's transaction
        // The first read of `step.Connection` or `step.Transaction` opens a connection to the database Acta uses and
        // begins the transaction. The command is made on that connection and carries that transaction, so its write is
        // part of what Acta commits. With Dapper the same write is
        // `connection.ExecuteScalarAsync<long>(sql, new { tubs, flavour }, transaction)`.
        public static async Task<long> TakeAsync(
            DbConnection connection,
            DbTransaction transaction,
            string flavour,
            int tubs,
            CancellationToken ct
        )
        {
            await using var take = connection.CreateCommand();
            take.Transaction = transaction;
            take.CommandText = "UPDATE shop_shelf SET tubs = tubs - @tubs WHERE flavour = @flavour RETURNING tubs";
            take.Parameters.Add(new SqliteParameter("@tubs", tubs));
            take.Parameters.Add(new SqliteParameter("@flavour", flavour));
            return (long)(await take.ExecuteScalarAsync(ct))!;
        }

        // learn: end

        public static async Task StockAsync(SqliteConnection connection, string flavour, int tubs)
        {
            await using var stock = connection.CreateCommand();
            stock.CommandText = """
                CREATE TABLE IF NOT EXISTS shop_shelf (flavour TEXT PRIMARY KEY, tubs INTEGER NOT NULL);
                INSERT INTO shop_shelf (flavour, tubs) VALUES (@flavour, @tubs);
                """;
            stock.Parameters.AddWithValue("@flavour", flavour);
            stock.Parameters.AddWithValue("@tubs", tubs);
            await stock.ExecuteNonQueryAsync();
        }

        public static async Task<long> CountAsync(SqliteConnection connection, string flavour)
        {
            await using var count = connection.CreateCommand();
            count.CommandText = "SELECT tubs FROM shop_shelf WHERE flavour = @flavour";
            count.Parameters.AddWithValue("@flavour", flavour);
            return (long)(await count.ExecuteScalarAsync())!;
        }
    }
}
