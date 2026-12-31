// How to number invoices without a gap
// A sequence hands out 1, 2, 3 under a name. Taken in the transaction that stores the invoice, a number is stored with
// it or given back. Here the first attempt throws after it took a number, the retry gets the same one, and a sale at the
// counter takes the next on a transaction of its own.
using System.Data.Common;
using Acta;
using Acta.Learn.SequenceNumbers;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

[assembly: JobNamespace("sequence-numbers")]

var builder = Host.CreateApplicationBuilder(args);
var provider = LocalDatabase.ResolveProvider(builder.Configuration);
if (!LocalDatabase.IsSqlite(provider))
{
    Console.WriteLine("This how-to keeps its invoice table in the same SQLite file as Acta's tables.");
    Console.WriteLine("Unset ACTA_LOCAL_PROVIDER (or set it to sqlite) and run again.");
    return;
}

builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<SequenceNumbersJobs>();
});

// One attempt fails on purpose, and the program prints what matters itself.
builder.Logging.AddFilter("Acta", LogLevel.Error);

using var host = builder.Build();
await host.StartAsync();
var jobs = host.Services.GetRequiredService<IJobs>();

// A series of its own for each run, so a second run against the same file starts at 1 again.
var series = $"invoice.{Guid.NewGuid().ToString("N")[..8]}";
await using var connection = new SqliteConnection(LocalDatabase.ResolveConnectionString(builder.Configuration, provider));
await connection.OpenAsync();
await Invoices.CreateTableAsync(connection);

var first = await jobs.EnqueueAsync(new CreateInvoice(series, "ada", Jam: true));
(await jobs.WaitAsync(first)).ThrowIfFailed();

// learn: 2. Take a number on your own transaction
// Outside a handler the number is taken on the transaction that stores the row. Another take of the same name waits until
// this one commits, so the number is taken late and little follows it.
await using (var transaction = connection.BeginTransaction())
{
    var number = await jobs.Sequences.NextAsync(transaction, series);
    await Invoices.InsertAsync(connection, transaction, series, number, "counter sale", CancellationToken.None);
    await transaction.CommitAsync();
    Console.WriteLine($"the counter sale took number {number}");
}

// learn: end

var last = await jobs.EnqueueAsync(new CreateInvoice(series, "grace", Jam: false));
(await jobs.WaitAsync(last)).ThrowIfFailed();

// learn: 3. Read the series
// Two jobs, one retry and a sale at the counter stored three invoices. The number of the attempt that failed was given
// back, so the series has no gap.
Console.WriteLine($"invoices stored: {string.Join(", ", await Invoices.NumbersAsync(connection, series))}");

// learn: end

// learn: 4. Go on from numbers you already have
// Set the floor outside the step. It never lowers an existing counter.
var creditNotes = series.Replace("invoice", "credit-note", StringComparison.Ordinal);
await jobs.Sequences.EnsureAsync(creditNotes, atLeast: 104283);
Console.WriteLine($"the credit notes go on at {await jobs.Sequences.NextAsync(creditNotes)}");

// learn: end

await host.StopAsync();

namespace Acta.Learn.SequenceNumbers
{
    public sealed record CreateInvoice(string Series, string Customer, bool Jam);

    public static class CreateInvoiceJob
    {
        // One attempt fails on purpose, so the job keeps a second.
        [Job("create-invoice", MaxAttempts = 2, Backoff = "0s")]
        public static async Task<long> Handle(CreateInvoice order, JobContext ctx, CancellationToken ct)
        {
            // learn: 1. Take the number in the step that stores the invoice
            // The step takes the number on its own transaction, so the number, the invoice and the step's record are stored
            // together or not at all. The first attempt throws after both writes: the rollback gives the number back, and
            // the second attempt takes it again. The body returns the number, so a replay answers it from the record.
            var number = await ctx.RunStepAsync("number-invoice", async step =>
            {
                var next = await step.NextSequenceAsync(order.Series);
                var connection = await step.GetDbConnectionAsync();
                var transaction = await step.GetDbTransactionAsync();
                await Invoices.InsertAsync(connection, transaction, order.Series, next, order.Customer, ct);
                Console.WriteLine($"[attempt {ctx.ExecutionNumber}] took number {next} (provisional until commit)");
                if (order.Jam && ctx.ExecutionNumber == 1)
                {
                    throw new InvalidOperationException("The printer jammed inside the body.");
                }

                return next;
            });

            // learn: end
            return number;
        }
    }

    /// <summary>The shop's invoices: the application's own table, in the database Acta uses.</summary>
    public static class Invoices
    {
        public static async Task InsertAsync(
            DbConnection connection,
            DbTransaction transaction,
            string series,
            long number,
            string customer,
            CancellationToken ct
        )
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO shop_invoices (series, number, customer) VALUES (@series, @number, @customer)";
            insert.Parameters.Add(new SqliteParameter("@series", series));
            insert.Parameters.Add(new SqliteParameter("@number", number));
            insert.Parameters.Add(new SqliteParameter("@customer", customer));
            await insert.ExecuteNonQueryAsync(ct);
        }

        public static async Task CreateTableAsync(SqliteConnection connection)
        {
            await using var create = connection.CreateCommand();
            create.CommandText =
                "CREATE TABLE IF NOT EXISTS shop_invoices (series TEXT, number INTEGER, customer TEXT NOT NULL, PRIMARY KEY (series, number))";
            await create.ExecuteNonQueryAsync();
        }

        public static async Task<List<long>> NumbersAsync(SqliteConnection connection, string series)
        {
            await using var read = connection.CreateCommand();
            read.CommandText = "SELECT number FROM shop_invoices WHERE series = @series ORDER BY number";
            read.Parameters.AddWithValue("@series", series);
            await using var reader = await read.ExecuteReaderAsync();
            var numbers = new List<long>();
            while (await reader.ReadAsync())
            {
                numbers.Add(reader.GetInt64(0));
            }

            return numbers;
        }
    }
}
