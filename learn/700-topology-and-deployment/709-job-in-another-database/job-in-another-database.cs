// How to start a job in another Acta database
// `orders` runs its everyday jobs on its own database and sends heavy work to the database of `ai`, another
// application, which deploys its job there and runs its worker. `orders` names that database by its connection with
// `AddLedger`, and its handler starts the job there with `jobs.For("ai")`. Both applications run in this one process.
using Acta;
using Acta.Learn.JobInAnotherDatabase;
using Acta.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Each application's database is a file of its own in the temp folder. A database keeps the name it first starts with,
// so these files serve this how-to alone.
var ordersDatabase = $"Data Source={Path.Combine(Path.GetTempPath(), "acta-job-in-another-database-orders.db")}";
var aiDatabase = $"Data Source={Path.Combine(Path.GetTempPath(), "acta-job-in-another-database-ai.db")}";

// Each host logs warnings only, so the program's own lines stand out. A first run warns as each database is named.
var aiBuilder = Host.CreateApplicationBuilder(args);
aiBuilder.Logging.SetMinimumLevel(LogLevel.Warning);
aiBuilder.Services.AddActa(j =>
{
    // learn: 1. Run the other application on its own database
    // `ai` names its database `ai`, deploys its job there and runs the worker. A named Acta database is a ledger, and
    // its name is permanent. `ai` starts first: `orders` can reach the database when it has the name and the job.
    j.UseSqlite(aiDatabase, o =>
    {
        o.LedgerName = "ai";
        o.MigrateOnStartup = true;
    });
    j.AddWorker<AiJobs>();
    // learn: end
});
using var aiHost = aiBuilder.Build();
await aiHost.StartAsync();

var ordersBuilder = Host.CreateApplicationBuilder(args);
ordersBuilder.Logging.SetMinimumLevel(LogLevel.Warning);
ordersBuilder.Services.AddActa(j =>
{
    j.UseSqlite(ordersDatabase, o =>
    {
        o.LedgerName = "orders";
        o.MigrateOnStartup = true;
    });
    j.AddWorker<OrdersJobs>();

    // learn: 2. Name the other database beside your own
    // `AddLedger` registers the `ai` database by its connection, under the name it carries. It belongs to `ai`:
    // `orders` never migrates it, deploys nothing to it and runs no worker on it. Nothing connects at startup.
    j.AddLedger("ai", l => l.UseSqlite(aiDatabase));
    // learn: end
});
using var ordersHost = ordersBuilder.Build();
await ordersHost.StartAsync();

var jobs = ordersHost.Services.GetRequiredService<IJobs>();
var publish = await jobs.CallAsync(OrdersJobs.PublishProduct(new PublishProduct("LAMP-1")));

// learn: 4. Follow the job in the database that holds it
// The ref is addressed to `ai`, so `For("ai")` follows it, and `orders`' own database refuses it.
var description = JobRef.Parse(publish.ValueOrThrow());
Console.WriteLine($"orders started {description}");
(await jobs.For("ai").WaitAsync(description)).ThrowIfFailed();
try
{
    await jobs.GetAsync(description);
}
catch (LedgerMismatchException refused)
{
    Console.WriteLine($"orders' own database refuses it: {refused.Message}");
}

// learn: end

await ordersHost.StopAsync();
await aiHost.StopAsync();

namespace Acta.Learn.JobInAnotherDatabase
{
    public sealed record PublishProduct(string Sku);

    public sealed record WriteDescription(string Sku);

    [JobNamespace("orders")]
    public sealed class PublishProductJob(IJobs jobs)
    {
        [Job("publish-product")]
        public async Task<string> Handle(PublishProduct product, JobContext ctx)
        {
            // learn: 3. Start the job there from a handler
            // `For` takes the name given to `AddLedger`, not a namespace, and answers `IJobs` on that database. Its first
            // call checks the database's schema and name. The enqueue wakes no worker of `ai`: the worker finds the job at
            // its next poll. A retry runs this line again, and the key made from this job's ref answers the job the
            // first attempt started.
            var description = await jobs.For("ai")
                .EnqueueAsync(AiJobs.WriteDescription(new WriteDescription(product.Sku)), o =>
                    o.IdempotencyKey($"write-description:{ctx.JobRef.Bare}")
                );
            // learn: end

            // As text the address keeps `@ai`; a ref in a job's result reads back bare.
            return description.JobRef.ToString();
        }
    }

    [JobNamespace("ai")]
    public static class WriteDescriptionJob
    {
        [Job("write-description")]
        public static void Handle(WriteDescription product) => Console.WriteLine($"[ai] wrote the description of {product.Sku}");
    }
}
