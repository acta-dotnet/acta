// How to save an entity and start its job in one EF Core save
// `db.Enqueue(...)` from `Acta.EntityFrameworkCore` stages a job on your DbContext, and the ordinary `SaveChangesAsync`
// writes it in the transaction that saves the entity, so the gelato batch and the job that freezes it commit together, or
// neither exists.
using Acta;
using Acta.EntityFrameworkCore;
using Acta.Learn.EnqueueWithEfCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

[assembly: JobNamespace("enqueue-with-ef-core")]

var builder = Host.CreateApplicationBuilder(args);

// The duplicate lot below fails on purpose, and EF Core would log its failure as an error.
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.None);
var provider = LocalDatabase.ResolveProvider(builder.Configuration);
if (!LocalDatabase.IsSqlite(provider))
{
    Console.WriteLine("This how-to keeps its gelato batches table in the same SQLite file as Acta's tables.");
    Console.WriteLine("Unset ACTA_LOCAL_PROVIDER (or set it to sqlite) and run again.");
    return;
}

builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<EnqueueWithEfCoreJobs>();
});

// learn: 1. Register the context with UseActa()
// `UseActa()` lets the context stage jobs. The context is registered in the container that holds Acta, because its save
// enqueues through that container's `IJobs`, and it uses Acta's own database, which lets one transaction cover both.
var connectionString = LocalDatabase.ResolveConnectionString(builder.Configuration, provider);
builder.Services.AddDbContext<GelatoDb>(o => o.UseSqlite(connectionString).UseActa());

// learn: end

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();
await using (var scope = host.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<GelatoDb>();
    await db.Database.ExecuteSqlRawAsync(
        "CREATE TABLE IF NOT EXISTS ef_gelato_batches (Id INTEGER PRIMARY KEY AUTOINCREMENT, Lot TEXT NOT NULL UNIQUE)"
    );
}

// A lot code of its own, so a second run against the same file churns its own batch.
var lot = $"pistachio-{Guid.NewGuid().ToString("N")[..8]}";

// learn: 2. Stage the job, then save
// `db.Enqueue(batch, b => ...)` builds the job's input when the save writes the batch, so it reads the id the database
// generates. `SaveChangesAsync` writes the batch and the job in one transaction, and `Receipt` holds the job's ref once
// it has.
StagedJob freeze;
await using (var scope = host.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<GelatoDb>();
    var batch = new GelatoBatch { Lot = lot };
    db.Batches.Add(batch);
    freeze = db.Enqueue(batch, b => new FreezeGelato(b.Id));
    await db.SaveChangesAsync();
    Console.WriteLine($"saved gelato batch #{batch.Id} ({batch.Lot})");
}

// learn: end

// learn: 3. A failed save writes neither
// The same lot again breaks the table's unique index, so the save rolls back, and the blast-freeze job staged beside the
// duplicate is never written. It stays staged on the context, as the unsaved batch does, until the context is disposed.
await using (var scope = host.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<GelatoDb>();
    var duplicate = new GelatoBatch { Lot = lot };
    db.Batches.Add(duplicate);
    var refused = db.Enqueue(duplicate, b => new FreezeGelato(b.Id));
    try
    {
        await db.SaveChangesAsync();
    }
    catch (DbUpdateException)
    {
        Console.WriteLine($"duplicate lot refused: its job written {(refused.Receipt is null ? "no" : "yes")}");
    }
}

// learn: end

(await jobs.WaitAsync(freeze.Receipt!)).ThrowIfFailed();
Console.WriteLine($"the batch's job: {(await jobs.GetAsync(freeze.Receipt!))?.Status.Code}");

await host.StopAsync();

namespace Acta.Learn.EnqueueWithEfCore
{
    public sealed class GelatoBatch
    {
        public int Id { get; set; }

        public string Lot { get; set; } = "";
    }

    public sealed class GelatoDb(DbContextOptions<GelatoDb> options) : DbContext(options)
    {
        public DbSet<GelatoBatch> Batches => Set<GelatoBatch>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<GelatoBatch>().ToTable("ef_gelato_batches");
    }

    public sealed record FreezeGelato(int BatchId);

    public static class FreezeGelatoJob
    {
        [Job("freeze-gelato")]
        public static void Handle(FreezeGelato input) => Console.WriteLine($"blast-froze gelato batch #{input.BatchId} to -18 C");
    }
}
