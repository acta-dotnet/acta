// How to start a job from a transaction in another database
// The shop keeps its orders in a database of its own, not Acta's. It writes an order and its job's request in one
// transaction there, the request as a row of an outbox table beside its orders, and a relay on the worker carries each
// committed row to Acta's database. The job exists if the transaction commits, and only then.
using Acta;
using Acta.Learn.ExternalOutbox;
using Acta.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("external-outbox")]

// The shop's own database: a SQLite file of its own, beside Acta's.
var shopDatabase = $"Data Source={Path.Combine(Path.GetTempPath(), "acta-external-outbox-shop.db")}";

// learn: Create the outbox table in the shop's database
// The table is the shop's, so Acta never creates it on its own. `ApplyOutboxAsync`, called from a deploy step or at
// startup in development, creates it when it is missing; a shop with migrations of its own adds `CreateOutboxScript()`
// to them instead.
await SqliteMigrations.ApplyOutboxAsync(shopDatabase);

// learn: end

await using var shop = new SqliteConnection(shopDatabase);
await shop.OpenAsync();
await ExecuteAsync(null, "CREATE TABLE IF NOT EXISTS orders (order_id TEXT PRIMARY KEY)");

// A run of its own, so a second run against the same files adds orders of its own.
var run = Guid.NewGuid().ToString("N")[..8];
var (kept, dropped) = ($"order-{run}-kept", $"order-{run}-dropped");

// learn: Insert the order and stage its job in one transaction of the shop's database
// `AddToActaOutboxAsync` writes the job's request as a row of the outbox table through the shop's own transaction, and
// answers the ref the job will have once the relay has carried the row. The shop has no `UseActa` and never connects to
// Acta's database.
JobRef keptRef;
await using (var transaction = shop.BeginTransaction())
{
    await ExecuteAsync(transaction, "INSERT INTO orders (order_id) VALUES (@id)", kept);
    keptRef = await transaction.AddToActaOutboxAsync(
        new EnqueueJobRequest("external-outbox", "fulfil-order", JobPayload.Json(new FulfilOrder(kept)))
    );
    await transaction.CommitAsync();
}

// learn: end
Console.WriteLine($"[shop] staged {keptRef} for {kept}, committed");

// learn: Roll back, and the job's row goes with the order
// The row is written through the transaction like the order, so the rollback takes both, and the relay never sees it.
JobRef droppedRef;
await using (var transaction = shop.BeginTransaction())
{
    await ExecuteAsync(transaction, "INSERT INTO orders (order_id) VALUES (@id)", dropped);
    droppedRef = await transaction.AddToActaOutboxAsync(
        new EnqueueJobRequest("external-outbox", "fulfil-order", JobPayload.Json(new FulfilOrder(dropped)))
    );
    await transaction.RollbackAsync();
}

// learn: end
Console.WriteLine($"[shop] staged {droppedRef} for {dropped}, rolled back");

var builder = Host.CreateApplicationBuilder(args);
builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);

    // learn: Run the relay on the worker of the job's namespace
    // Every five seconds the relay reads the shop's outbox table and enqueues each committed row in Acta's database, as a
    // job of this namespace under the ref staging answered. A row waits in the shop's table until then, so the shop needs
    // no worker running when it stages.
    j.AddWorker<ExternalOutboxJobs>(worker => worker.AddOutboxRelay("shop", source => source.UseSqlite(shopDatabase)));
    // learn: end
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

// No job holds the ref until the relay has carried its row.
while (await jobs.GetAsync(keptRef) is null)
{
    await Task.Delay(200);
}

await jobs.WaitAsync(keptRef);
Console.WriteLine($"committed:   job {await JobAsync(keptRef)}");
Console.WriteLine($"rolled back: job {await JobAsync(droppedRef)}");

await host.StopAsync();

async Task<string> JobAsync(JobRef jobRef) => (await jobs.GetAsync(jobRef))?.Status.Code ?? "none";

async Task ExecuteAsync(SqliteTransaction? transaction, string sql, string? orderId = null)
{
    await using var command = shop.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = sql;
    if (orderId is not null)
    {
        command.Parameters.AddWithValue("@id", orderId);
    }
    await command.ExecuteNonQueryAsync();
}

namespace Acta.Learn.ExternalOutbox
{
    public sealed record FulfilOrder(string OrderId);

    public static class FulfilOrderJob
    {
        [Job("fulfil-order")]
        public static Task Handle(FulfilOrder order, JobContext ctx)
        {
            Console.WriteLine($"[worker] fulfilled {order.OrderId} as {ctx.JobRef}");
            return Task.CompletedTask;
        }
    }
}
