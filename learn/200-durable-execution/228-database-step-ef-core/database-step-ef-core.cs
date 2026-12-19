// How to save through your DbContext in a database step
// `step.Db<ShopDb>()` from `Acta.EntityFrameworkCore` hands the body of a database step your DbContext on the step's
// transaction, so the ordinary `SaveChangesAsync` stores the order, its invoice job and the step's record together, or
// none of them. Here the first attempt throws after its save, and two attempts store one order and one job.
using Acta;
using Acta.EntityFrameworkCore;
using Acta.Learn.DatabaseStepEfCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

[assembly: JobNamespace("database-step-ef-core")]

var builder = Host.CreateApplicationBuilder(args);

// EF Core logs every command it runs, and the first attempt fails on purpose: the program prints what matters itself.
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.None);
builder.Logging.AddFilter("Acta", LogLevel.Error);
var provider = LocalDatabase.ResolveProvider(builder.Configuration);
if (!LocalDatabase.IsSqlite(provider))
{
    Console.WriteLine("This how-to keeps its orders table in the same SQLite file as Acta's tables.");
    Console.WriteLine("Unset ACTA_LOCAL_PROVIDER (or set it to sqlite) and run again.");
    return;
}

builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<DatabaseStepEfCoreJobs>();
});

// learn: 1. Register the context with UseActa()
// A database step makes its context from the options the context is registered with, in the container that holds
// Acta. `UseActa()` is the line `db.Enqueue` asks for too, and the context uses the database Acta uses, which lets one
// transaction cover both.
var connectionString = LocalDatabase.ResolveConnectionString(builder.Configuration, provider);
builder.Services.AddDbContext<ShopDb>(o => o.UseSqlite(connectionString).UseActa());

// learn: end

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();
await using (var scope = host.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
    await db.Database.ExecuteSqlRawAsync(
        "CREATE TABLE IF NOT EXISTS ef_step_orders (Id INTEGER PRIMARY KEY AUTOINCREMENT, Customer TEXT NOT NULL)"
    );
}

// A customer of its own for each run, so a second run against the same file counts its own orders.
var customer = $"ada-{Guid.NewGuid().ToString("N")[..8]}";
var place = await jobs.EnqueueAsync(new PlaceOrder(customer));
(await jobs.WaitAsync(place)).ThrowIfFailed();

// learn: 3. Count what two attempts stored
// The first attempt saved its order and staged job, and its rollback took both back. The second stored the order, the
// invoice job and the step's record in one commit.
await using (var scope = host.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
    var orders = await db.Orders.CountAsync(o => o.Customer == customer);
    var invoices = (await jobs.ListAsync(new ListJobsQuery(CorrelationKey: customer))).Items;
    (await jobs.WaitAsync(invoices[0].JobRef)).ThrowIfFailed();
    Console.WriteLine($"two attempts stored: {orders} order, {invoices.Count} invoice job");
}

// learn: end

await host.StopAsync();

namespace Acta.Learn.DatabaseStepEfCore
{
    public sealed class Order
    {
        public int Id { get; set; }

        public string Customer { get; set; } = "";
    }

    public sealed class ShopDb(DbContextOptions<ShopDb> options) : DbContext(options)
    {
        public DbSet<Order> Orders => Set<Order>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<Order>().ToTable("ef_step_orders");
    }

    public sealed record PlaceOrder(string Customer);

    public sealed record SendInvoice(int OrderId);

    public sealed class PlaceOrderJob
    {
        // The first attempt fails on purpose, so the job keeps a second.
        [Job("place-order", MaxAttempts = 2, Backoff = "0s")]
        public async Task Handle(PlaceOrder input, JobContext ctx, CancellationToken ct)
        {
            // learn: 2. Ask the step for the context, and save
            // `step.Db<ShopDb>()` makes a context for this run of the body, on the step's transaction, and the step
            // disposes it. `db.Enqueue(order, o => ...)` builds the invoice job's input when the save writes the order,
            // so it reads the generated id. The body saves before it returns, and Acta commits the order, the job and
            // the step's record together. The first attempt throws after its save, and nothing of it is stored.
            var orderId = await ctx.RunDbStepAsync("save-order", async step =>
            {
                var db = step.Db<ShopDb>();
                var order = new Order { Customer = input.Customer };
                db.Orders.Add(order);
                db.Enqueue(order, o => new SendInvoice(o.Id), o => o.CorrelationKey(input.Customer));
                await db.SaveChangesAsync(ct);
                Console.WriteLine($"[attempt {ctx.ExecutionNumber}] the body saved an order for {input.Customer}");
                if (ctx.ExecutionNumber == 1)
                {
                    throw new InvalidOperationException("The app failed after the save and before the body returned.");
                }

                return order.Id;
            });

            // learn: end

            Console.WriteLine($"[attempt {ctx.ExecutionNumber}] order #{orderId} placed");
        }
    }

    public static class SendInvoiceJob
    {
        [Job("send-invoice")]
        public static void Handle(SendInvoice input) => Console.WriteLine($"invoice sent for order #{input.OrderId}");
    }
}
