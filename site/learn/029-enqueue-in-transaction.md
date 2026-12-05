# How to save a record and start its job in one transaction

`EnqueueAsync` takes your open transaction, so the order row and the job that fulfils it commit together, or neither exists.

## 1. Insert the record and enqueue its job on one transaction

`connection` is a `SqliteConnection` the program opens on Acta's own connection string, so the orders table and Acta's tables are in one database. The transaction is yours: Acta writes the job through it and never commits it, rolls it back, or retries it. No worker sees the job before the commit. `ExecuteAsync` is the program's own helper that runs one SQL command on the transaction, and `kept` is the order's id.

The lines that matter:

```csharp
EnqueueJobResponse committed;
await using (var transaction = connection.BeginTransaction())
{
    await ExecuteAsync(transaction, "INSERT INTO shop_orders (order_id) VALUES (@id)", kept);
    committed = await jobs.EnqueueAsync(transaction, new FulfilOrder(kept));
    await transaction.CommitAsync();
}
```

In `enqueue-in-transaction.cs` (excerpt):

```csharp
// A run of its own, so a second run against the same file adds its own two orders.
var run = Guid.NewGuid().ToString("N")[..8];
var (kept, dropped) = ($"order-{run}-kept", $"order-{run}-dropped");

EnqueueJobResponse committed;
await using (var transaction = connection.BeginTransaction())
{
    await ExecuteAsync(transaction, "INSERT INTO shop_orders (order_id) VALUES (@id)", kept);
    committed = await jobs.EnqueueAsync(transaction, new FulfilOrder(kept));
    await transaction.CommitAsync();
}
```

## 2. Roll back, and neither the record nor the job exists

The answer of an enqueue is provisional until the commit. After a rollback its job ref names nothing.

The lines that matter:

```csharp
EnqueueJobResponse rolledBack;
await using (var transaction = connection.BeginTransaction())
{
    await ExecuteAsync(transaction, "INSERT INTO shop_orders (order_id) VALUES (@id)", dropped);
    rolledBack = await jobs.EnqueueAsync(transaction, new FulfilOrder(dropped));
    await transaction.RollbackAsync();
}
```

In `enqueue-in-transaction.cs` (excerpt):

```csharp
EnqueueJobResponse rolledBack;
await using (var transaction = connection.BeginTransaction())
{
    await ExecuteAsync(transaction, "INSERT INTO shop_orders (order_id) VALUES (@id)", dropped);
    rolledBack = await jobs.EnqueueAsync(transaction, new FulfilOrder(dropped));
    await transaction.RollbackAsync();
}

await jobs.WaitAsync(committed.JobRef);
Console.WriteLine($"committed:   order row {await OrderExistsAsync(kept)}, job {await JobAsync(committed.JobRef)}");
Console.WriteLine($"rolled back: order row {await OrderExistsAsync(dropped)}, job {await JobAsync(rolledBack.JobRef)}");

await host.StopAsync();
```

## 3. The job it acts on

`enqueue-in-transaction.cs` (excerpt):

```csharp
public static class FulfilOrderJob
{
    [Job("fulfil-order")]
    public static void Handle(FulfilOrder order) => Console.WriteLine($"[{order.OrderId[^4..]}] order fulfilled");
}
```

## 4. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/000-fundamentals/029-enqueue-in-transaction
```

Its output must contain:

```text
[kept] order fulfilled
committed:   order row yes, job succeeded
rolled back: order row no, job none
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The transaction is yours. Acta never opens, commits, rolls back, disposes, or retries it, and any exception inside it means rolling back the whole of it.
- The answer of the enqueue is provisional until the commit and dead after a rollback. Keep or show the job's ref only once the commit has returned.
- No wake-up is published for an enqueue in a transaction, so a worker finds the job on its next poll after the commit.
- There is no `CallAsync` in a transaction and no handle: the job is invisible until the commit, so nothing could wait for it.
- The record's table has to live in the database Acta uses. Work for a separate database is handed over through an outbox.
- A request that may arrive twice still needs an idempotency key on the enqueue, as in [keep a repeated request from creating a second job](/learn/010-idempotency-key.md).
- The name in `[Job("fulfil-order")]` and the namespace in `[assembly: JobNamespace("enqueue-in-transaction")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `FulfilOrder` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `fulfil-order-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## Check yourself

1. The transaction rolls back after the enqueue. What happens to the job?
   - a) It runs, and fails when it finds no order
   - b) It never existed
   - c) It stays ready until someone cancels it
   - Answer: b. The job's row was written through the same transaction as the order's row, so the rollback took both, and no worker ever saw the job.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/000-fundamentals/029-enqueue-in-transaction/enqueue-in-transaction.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to save an entity and start its job in one EF Core save](/learn/030-enqueue-with-ef-core.md)
