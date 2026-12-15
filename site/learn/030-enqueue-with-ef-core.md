# How to save an entity and start its job in one EF Core save

`db.Enqueue(...)` from `Acta.EntityFrameworkCore` stages a job on your DbContext, and the ordinary `SaveChangesAsync` writes it in the transaction that saves the entity, so the gelato batch and the job that freezes it commit together, or neither exists.

## 1. Register the context with UseActa()

`UseActa()` lets the context stage jobs. The context is registered in the container that holds Acta, because its save enqueues through that container's `IJobs`, and it uses Acta's own database, which lets one transaction cover both.

The lines that matter:

```csharp
var connectionString = LocalDatabase.ResolveConnectionString(builder.Configuration, provider);
builder.Services.AddDbContext<GelatoDb>(o => o.UseSqlite(connectionString).UseActa());
```

In `enqueue-with-ef-core.cs` (excerpt):

```csharp
builder.Services.AddActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<EnqueueWithEfCoreJobs>();
});

var connectionString = LocalDatabase.ResolveConnectionString(builder.Configuration, provider);
builder.Services.AddDbContext<GelatoDb>(o => o.UseSqlite(connectionString).UseActa());

using var host = builder.Build();
await host.StartAsync();
```

## 2. Stage the job, then save

`db.Enqueue(batch, b => ...)` builds the job's input when the save writes the batch, so it reads the id the database generates. `SaveChangesAsync` writes the batch and the job in one transaction, and `Receipt` holds the job's ref once it has.

The lines that matter:

```csharp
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
```

In `enqueue-with-ef-core.cs` (excerpt):

```csharp
// A lot code of its own, so a second run against the same file churns its own batch.
var lot = $"pistachio-{Guid.NewGuid().ToString("N")[..8]}";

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
```

## 3. A failed save writes neither

The same lot again breaks the table's unique index, so the save rolls back, and the blast-freeze job staged beside the duplicate is never written. It stays staged on the context, as the unsaved batch does, until the context is disposed.

The lines that matter:

```csharp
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
```

In `enqueue-with-ef-core.cs` (excerpt):

```csharp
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

(await jobs.WaitAsync(freeze.Receipt!)).ThrowIfFailed();
Console.WriteLine($"the batch's job: {(await jobs.GetAsync(freeze.Receipt!))?.Status.Code}");

await host.StopAsync();
```

## 4. The job it acts on

`enqueue-with-ef-core.cs` (excerpt):

```csharp
public static class FreezeGelatoJob
{
    [Job("freeze-gelato")]
    public static void Handle(FreezeGelato input) => Console.WriteLine($"blast-froze gelato batch #{input.BatchId} to -18 C");
}
```

## 5. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/000-fundamentals/030-enqueue-with-ef-core
```

Its output must contain:

```text
saved gelato batch #
blast-froze gelato batch #
duplicate lot refused: its job written no
the batch's job: succeeded
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- Add `.UseActa()` to the context's options where the context is registered, in the container that holds `AddActa`. `db.Enqueue` on a context without it throws at the call and names the line to add.
- Save with `SaveChangesAsync`. The synchronous `SaveChanges` refuses a context with staged jobs and writes nothing.
- When the input already has every value it needs, pass it directly (`db.Enqueue(new FreezeGelato(batchId))`). A job that needs a key the database generates takes the entity form, `db.Enqueue(batch, b => ...)`: the batch object holds its generated id only once the save has committed. Loaded navigation references are copied onto `b`, though a related entity inserted in the same save gets its own generated key only after the commit (read `b.FlavorId` rather than `b.Flavor.Id`).
- `Receipt` and `Ref` are null until a save has written the job. Inside a transaction you opened on the context, the job and both properties are provisional until you commit, and the save joins that transaction instead of opening its own.
- A failed or cancelled save keeps its staged jobs, as EF Core keeps the entities it could not save, so saving again writes both. Disposing the context drops them.
- Under `UseActa()`, the batch's table has to live in the database Acta uses. When your data lives in another database, register the context with `.UseActaOutbox()` instead: the same `db.Enqueue(...)` and `SaveChangesAsync` write an outbox row for a relay to carry, as in [start a job from a transaction in another database](/learn/708-external-outbox.md).
- Under a retrying execution strategy a commit that landed and still reported a failure is saved again, the batch and the job alike. A job that must not be enqueued twice takes an idempotency key, as in [keep a repeated request from creating a second job](/learn/010-idempotency-key.md).
- In a handler, give each step a context of its own from `IDbContextFactory<T>`: a context shared across steps saves a failed step's rows and staged jobs with the next step's save.
- On SQLite the save holds the database's one write lock until it commits, so code that runs inside the save calls nothing in Acta outside it.
- The name in `[Job("freeze-gelato")]` and the namespace in `[assembly: JobNamespace("enqueue-with-ef-core")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `FreezeGelato` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `freeze-gelato-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## Check yourself

1. The save of the duplicate gelato batch throws. What happened to the job staged beside it?
   - a) It was enqueued, and fails when it finds no batch
   - b) It was never written, and it stays staged on the context
   - c) It runs once any other context saves
   - Answer: b. The job is written in the transaction that saves the batch, so the rollback leaves neither. A failed save keeps its staged jobs, as EF Core keeps the batch it could not save, so a corrected save writes both, and disposing the context drops them.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/000-fundamentals/030-enqueue-with-ef-core/enqueue-with-ef-core.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to find a job by its idempotency key](/learn/014-read-by-idempotency-key.md)
