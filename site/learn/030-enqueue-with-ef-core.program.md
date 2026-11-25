# The whole program: save an entity and start its job in one EF Core save

The how-to is [/learn/030-enqueue-with-ef-core.md](/learn/030-enqueue-with-ef-core.md). This file holds every source file of `learn/000-fundamentals/030-enqueue-with-ef-core` as it is compiled.

## Not in the packages

`UseLocalDatabase` is a helper of the Acta repository (`support/`), used so every program runs on SQLite, PostgreSQL or SQL Server. Do not copy it into an application: register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`, as in [how to run your first job](/learn/001-hello-acta.md). The rows a lab prints come from SQL views, which are the operator's contract; application code reads the same facts through `IJobs` and `IActaOperations`.

## The whole program

### enqueue-with-ef-core.cs

```csharp
// How to save an entity and start its job in one EF Core save
// `db.Enqueue(...)` from `Acta.EntityFrameworkCore` stages a job on your DbContext, and the ordinary `SaveChangesAsync`
// writes it in the transaction that saves the entity, so the order and the job that fulfils it commit together, or
// neither exists.
using Acta;
using Acta.EntityFrameworkCore;
using Acta.Learn.EnqueueWithEfCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var builder = Host.CreateApplicationBuilder(args);

// The duplicate order below fails on purpose, and EF Core would log its failure as an error.
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.None);
var provider = LocalDatabase.ResolveProvider(builder.Configuration);
if (!LocalDatabase.IsSqlite(provider))
{
    Console.WriteLine("This how-to keeps its orders table in the same SQLite file as Acta's tables.");
    Console.WriteLine("Unset ACTA_LOCAL_PROVIDER (or set it to sqlite) and run again.");
    return;
}

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.Run<EnqueueWithEfCoreJobs>("enqueue-with-ef-core");
});

// learn: 1. Register the context with UseActa()
// `UseActa()` lets the context stage jobs. The context is registered in the container that holds Acta, because its save
// enqueues through that container's `IJobs`, and it uses Acta's own database, which lets one transaction cover both.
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
        "CREATE TABLE IF NOT EXISTS ef_orders (Id INTEGER PRIMARY KEY AUTOINCREMENT, Number TEXT NOT NULL UNIQUE)"
    );
}

// A number of its own, so a second run against the same file adds its own order.
var number = $"order-{Guid.NewGuid().ToString("N")[..8]}";

// learn: 2. Stage the job, then save
// `db.Enqueue(order, o => ...)` builds the job's input when the save writes the order, so it reads the id the database
// generates. `SaveChangesAsync` writes the order and the job in one transaction, and `Receipt` holds the job's ref once
// it has.
StagedJob fulfil;
await using (var scope = host.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
    var order = new Order { Number = number };
    db.Orders.Add(order);
    fulfil = db.Enqueue(order, o => EnqueueWithEfCoreJobs.FulfilOrder(new FulfilOrder(o.Id, o.Number)));
    await db.SaveChangesAsync();
    Console.WriteLine($"saved order #{order.Id}");
}

// learn: end

// learn: 3. A failed save writes neither
// The same number again breaks the table's unique index, so the save rolls back, and the job staged beside the duplicate
// is never written. It stays staged on the context, as the unsaved order does, until the context is disposed.
await using (var scope = host.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
    var duplicate = new Order { Number = number };
    db.Orders.Add(duplicate);
    var refused = db.Enqueue(duplicate, o => EnqueueWithEfCoreJobs.FulfilOrder(new FulfilOrder(o.Id, o.Number)));
    try
    {
        await db.SaveChangesAsync();
    }
    catch (DbUpdateException)
    {
        Console.WriteLine($"duplicate refused: its job written {(refused.Receipt is null ? "no" : "yes")}");
    }
}

// learn: end

await jobs.WaitAsync(fulfil.Receipt!.JobRef);
Console.WriteLine($"the order's job: {(await jobs.GetAsync(fulfil.Receipt.JobRef))?.Status.Code}");

await host.StopAsync();

namespace Acta.Learn.EnqueueWithEfCore
{
    public sealed class Order
    {
        public int Id { get; set; }

        public string Number { get; set; } = "";
    }

    public sealed class ShopDb(DbContextOptions<ShopDb> options) : DbContext(options)
    {
        public DbSet<Order> Orders => Set<Order>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<Order>().ToTable("ef_orders");
    }

    public sealed record FulfilOrder(int OrderId, string Number);

    public static class FulfilOrderJob
    {
        [Job("fulfil-order")]
        public static void Handle(FulfilOrder order) => Console.WriteLine($"fulfilled order #{order.OrderId}");
    }
}
```

