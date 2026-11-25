# How to save an entity and start its job in one EF Core save

`db.Enqueue(...)` from `Acta.EntityFrameworkCore` stages a job on your DbContext, and the ordinary `SaveChangesAsync` writes it in the transaction that saves the entity, so the order and the job that fulfils it commit together, or neither exists.

- Section: Start jobs, step 12
- Program: `learn/000-fundamentals/030-enqueue-with-ef-core` in https://github.com/acta-dotnet/acta (one compiled project)
- Status: Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.
- Rules: [/llms.txt](/llms.txt) is the contract every handler follows; "Remember" below carries the rules that bite this task.
- Release: the one /llms.txt names at its top.
- Page for people: /learn/030-enqueue-with-ef-core
- New to Acta: it is durable execution for .NET, a library with its state in the app's SQL database; the first run is in /llms.txt.

## 1. Register the context with UseActa()

`UseActa()` lets the context stage jobs. The context is registered in the container that holds Acta, because its save enqueues through that container's `IJobs`, and it uses Acta's own database, which lets one transaction cover both.

The lines that matter:

```csharp
var connectionString = LocalDatabase.ResolveConnectionString(builder.Configuration, provider);
builder.Services.AddDbContext<ShopDb>(o => o.UseSqlite(connectionString).UseActa());
```

In `enqueue-with-ef-core.cs` (excerpt):

```csharp
builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.Run<EnqueueWithEfCoreJobs>("enqueue-with-ef-core");
});

var connectionString = LocalDatabase.ResolveConnectionString(builder.Configuration, provider);
builder.Services.AddDbContext<ShopDb>(o => o.UseSqlite(connectionString).UseActa());

using var host = builder.Build();
await host.StartAsync();
```

## 2. Stage the job, then save

`db.Enqueue(order, o => ...)` builds the job's input when the save writes the order, so it reads the id the database generates. `SaveChangesAsync` writes the order and the job in one transaction, and `Receipt` holds the job's ref once it has.

The lines that matter:

```csharp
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
```

In `enqueue-with-ef-core.cs` (excerpt):

```csharp
// A number of its own, so a second run against the same file adds its own order.
var number = $"order-{Guid.NewGuid().ToString("N")[..8]}";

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
```

## 3. A failed save writes neither

The same number again breaks the table's unique index, so the save rolls back, and the job staged beside the duplicate is never written. It stays staged on the context, as the unsaved order does, until the context is disposed.

The lines that matter:

```csharp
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
```

In `enqueue-with-ef-core.cs` (excerpt):

```csharp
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

await jobs.WaitAsync(fulfil.Receipt!.JobRef);
Console.WriteLine($"the order's job: {(await jobs.GetAsync(fulfil.Receipt.JobRef))?.Status.Code}");

await host.StopAsync();
```

## 4. The job it acts on

`enqueue-with-ef-core.cs` (excerpt):

```csharp
public static class FulfilOrderJob
{
    [Job("fulfil-order")]
    public static void Handle(FulfilOrder order) => Console.WriteLine($"fulfilled order #{order.OrderId}");
}
```

## 5. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/000-fundamentals/030-enqueue-with-ef-core
```

Its output must contain:

```text
saved order #
fulfilled order #
duplicate refused: its job written no
the order's job: succeeded
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- Add `.UseActa()` to the context's options where the context is registered, in the container that holds `UseActa`. `db.Enqueue` on a context without it throws at the call and names the line to add.
- Save with `SaveChangesAsync`. The synchronous `SaveChanges` refuses a context with staged jobs and writes nothing.
- A job that needs a key the database generates takes the entity form, `db.Enqueue(order, o => ...)`: the order object holds its generated id only once the save has committed.
- `Receipt` is null until a save has written the job. Inside a transaction you opened on the context, the job and its receipt are provisional until you commit, and the save joins that transaction instead of opening its own.
- A failed or cancelled save keeps its staged jobs, as EF Core keeps the entities it could not save, so saving again writes both. Disposing the context drops them.
- The order's table has to live in the database Acta uses. Work for a separate database is handed over through an outbox.
- Under a retrying execution strategy a commit that landed and still reported a failure is saved again, the order and the job alike. A job that must not be enqueued twice takes an idempotency key, as in [keep a repeated request from creating a second job](/learn/010-idempotency-key.md).
- In a handler, give each step a context of its own from `IDbContextFactory<T>`: a context shared across steps saves a failed step's rows and staged jobs with the next step's save.
- On SQLite the save holds the database's one write lock until it commits, so code that runs inside the save calls nothing in Acta outside it.
- The name in `[Job("fulfil-order")]` and the namespace in `Run<EnqueueWithEfCoreJobs>("enqueue-with-ef-core")` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `FulfilOrder` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `fulfil-order-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## Check yourself

1. The save of the duplicate order throws. What happened to the job staged beside it?
   - a) It was enqueued, and fails when it finds no order
   - b) It was never written, and it stays staged on the context
   - c) It runs once any other context saves
   - Answer: b. The job is written in the transaction that saves the order, so the rollback leaves neither. A failed save keeps its staged jobs, as EF Core keeps the order it could not save, so a corrected save writes both, and disposing the context drops them.

## Not in the packages

`UseLocalDatabase` is a helper of the Acta repository (`support/`), used so every program runs on SQLite, PostgreSQL or SQL Server. Do not copy it into an application: register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`, as in [how to run your first job](/learn/001-hello-acta.md). The rows a lab prints come from SQL views, which are the operator's contract; application code reads the same facts through `IJobs` and `IActaOperations`.

## Next

- [How to find a job by its idempotency key](/learn/014-read-by-idempotency-key.md)

## More

- [The whole program](/learn/030-enqueue-with-ef-core.program.md): every file as compiled, 120 lines.
