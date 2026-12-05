# How to start a job from a transaction in another database

The shop keeps its orders in a database of its own, not Acta's. It writes an order and its job's request in one transaction there, the request as a row of an outbox table beside its orders, and a relay on the worker carries each committed row to Acta's database. The job exists if the transaction commits, and only then.

## 1. Create the outbox table in the shop's database

The table is the shop's, so Acta never creates it on its own. `ApplyOutboxAsync`, called from a deploy step or at startup in development, creates it when it is missing; a shop with migrations of its own adds `CreateOutboxScript()` to them instead.

The lines that matter:

```csharp
await SqliteMigrations.ApplyOutboxAsync(shopDatabase);
```

In `external-outbox.cs` (excerpt):

```csharp
[assembly: JobNamespace("external-outbox")]

// The shop's own database: a SQLite file of its own, beside Acta's.
var shopDatabase = $"Data Source={Path.Combine(Path.GetTempPath(), "acta-external-outbox-shop.db")}";

await SqliteMigrations.ApplyOutboxAsync(shopDatabase);

await using var shop = new SqliteConnection(shopDatabase);
await shop.OpenAsync();
await ExecuteAsync(null, "CREATE TABLE IF NOT EXISTS orders (order_id TEXT PRIMARY KEY)");
```

## 2. Insert the order and stage its job in one transaction of the shop's database

`AddToActaOutboxAsync` writes the job's request as a row of the outbox table through the shop's own transaction, and answers the ref the job will have once the relay has carried the row. The shop has no `UseActa` and never connects to Acta's database.

The lines that matter:

```csharp
JobRef keptRef;
await using (var transaction = shop.BeginTransaction())
{
    await ExecuteAsync(transaction, "INSERT INTO orders (order_id) VALUES (@id)", kept);
    keptRef = await transaction.AddToActaOutboxAsync(
        new EnqueueJobRequest("external-outbox", "fulfil-order", JobPayload.Json(new FulfilOrder(kept)))
    );
    await transaction.CommitAsync();
}
```

In `external-outbox.cs` (excerpt):

```csharp
// A run of its own, so a second run against the same files adds orders of its own.
var run = Guid.NewGuid().ToString("N")[..8];
var (kept, dropped) = ($"order-{run}-kept", $"order-{run}-dropped");

JobRef keptRef;
await using (var transaction = shop.BeginTransaction())
{
    await ExecuteAsync(transaction, "INSERT INTO orders (order_id) VALUES (@id)", kept);
    keptRef = await transaction.AddToActaOutboxAsync(
        new EnqueueJobRequest("external-outbox", "fulfil-order", JobPayload.Json(new FulfilOrder(kept)))
    );
    await transaction.CommitAsync();
}
Console.WriteLine($"[shop] staged {keptRef} for {kept}, committed");
```

## 3. Roll back, and the job's row goes with the order

The row is written through the transaction like the order, so the rollback takes both, and the relay never sees it.

The lines that matter:

```csharp
JobRef droppedRef;
await using (var transaction = shop.BeginTransaction())
{
    await ExecuteAsync(transaction, "INSERT INTO orders (order_id) VALUES (@id)", dropped);
    droppedRef = await transaction.AddToActaOutboxAsync(
        new EnqueueJobRequest("external-outbox", "fulfil-order", JobPayload.Json(new FulfilOrder(dropped)))
    );
    await transaction.RollbackAsync();
}
```

In `external-outbox.cs` (excerpt):

```csharp
JobRef droppedRef;
await using (var transaction = shop.BeginTransaction())
{
    await ExecuteAsync(transaction, "INSERT INTO orders (order_id) VALUES (@id)", dropped);
    droppedRef = await transaction.AddToActaOutboxAsync(
        new EnqueueJobRequest("external-outbox", "fulfil-order", JobPayload.Json(new FulfilOrder(dropped)))
    );
    await transaction.RollbackAsync();
}
Console.WriteLine($"[shop] staged {droppedRef} for {dropped}, rolled back");
```

## 4. Run the relay on the worker of the job's namespace

Every five seconds the relay reads the shop's outbox table and enqueues each committed row in Acta's database, as a job of this namespace under the ref staging answered. A row waits in the shop's table until then, so the shop needs no worker running when it stages.

The lines that matter:

```csharp
j.AddWorker<ExternalOutboxJobs>(worker => worker.AddOutboxRelay("shop", source => source.UseSqlite(shopDatabase)));
```

In `external-outbox.cs` (excerpt):

```csharp
var builder = Host.CreateApplicationBuilder(args);
builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);

    j.AddWorker<ExternalOutboxJobs>(worker => worker.AddOutboxRelay("shop", source => source.UseSqlite(shopDatabase)));
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();
```

## 5. The job it acts on

`external-outbox.cs` (excerpt):

```csharp
public static class FulfilOrderJob
{
    [Job("fulfil-order")]
    public static Task Handle(FulfilOrder order, JobContext ctx)
    {
        Console.WriteLine($"[worker] fulfilled {order.OrderId} as {ctx.JobRef}");
        return Task.CompletedTask;
    }
}
```

## 6. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/700-topology-and-deployment/708-external-outbox
```

Its output must contain:

```text
-kept, committed
-dropped, rolled back
[worker] fulfilled order-
committed:   job succeeded
rolled back: job none
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The outbox table lives in the shop's database, so it comes from the shop's own migrations (`SqliteMigrations.CreateOutboxScript()`) or `ApplyOutboxAsync`; Acta never creates it on its own. A table other than `acta_outbox` must match `source.Table`.
- Staging needs no `UseActa` and no connection to Acta's database. `AddToActaOutboxAsync` is an extension of the provider package on the provider's own transaction, `SqliteTransaction` here, and the row commits or rolls back with the shop's own writes.
- Staging answers the ref of the job the relay enqueues for the row. Like the shop's own rows, it is provisional until the commit, and it names no job until the relay has carried the row: `GetAsync` answers null until then, and `WaitAsync` throws.
- The staged ref is bare. A database with a name, a ledger in Acta's word, answers the job's ref with the name (`job_...@eu`), so compare it with the staged one by `Bare`.
- The relay is `sys.outbox` on a worker of the job's namespace, registered with `AddOutboxRelay`. It runs every five seconds, which is the pickup floor, since an outbox row wakes no worker. A namespace has at most one source, and the source's provider is independent of the one Acta's database runs on.
- A delivered row is deleted from the outbox. A row the relay cannot deliver stays in the table, quarantined, until an operator requeues or discards it.
- An `IdempotencyKey` on the request works as on a direct enqueue. The outbox does not make execution exactly-once: the handler still owns the idempotency of its side effects.
- The name in `[Job("fulfil-order")]` and the namespace in `[assembly: JobNamespace("external-outbox")]` are stored with every job, and the shop's request names both as strings: a row naming a job no worker has deployed is refused and retried, then quarantined. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `FulfilOrder` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `fulfil-order-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## Check yourself

1. The shop commits an order while Acta's database is down. What happens to the order's job?
   - a) The commit fails, because the job cannot be written
   - b) The job is lost, and the order has to be placed again
   - c) Its row waits in the shop's outbox table until a relay carries it
   - Answer: c. Staging writes to the shop's database alone, so the commit never touches Acta's. The program shows it: both orders are staged before its worker starts, and the relay carries the committed one once it runs.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/700-topology-and-deployment/708-external-outbox/external-outbox.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to start a job in another Acta database](/learn/709-job-in-another-database.md)
