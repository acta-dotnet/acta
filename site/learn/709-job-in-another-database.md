# How to start a job in another Acta database

`orders` runs its everyday jobs on its own database and sends heavy work to the database of `ai`, another application, which deploys its job there and runs its worker. `orders` names that database by its connection with `AddLedger`, and its handler starts the job there with `jobs.For("ai")`. Both applications run in this one process.

## 1. Run the other application on its own database

`ai` names its database `ai`, deploys its job there and runs the worker. A named Acta database is a ledger, and its name is permanent. `ai` starts first: `orders` can reach the database when it has the name and the job.

The lines that matter:

```csharp
j.UseSqlite(aiDatabase, o =>
{
    o.LedgerName = "ai";
    o.MigrateOnStartup = true;
});
j.AddWorker<AiJobs>();
```

In `job-in-another-database.cs` (excerpt):

```csharp
// Each host logs warnings only, so the program's own lines stand out. A first run warns as each database is named.
var aiBuilder = Host.CreateApplicationBuilder(args);
aiBuilder.Logging.SetMinimumLevel(LogLevel.Warning);
aiBuilder.Services.AddActa(j =>
{
    j.UseSqlite(aiDatabase, o =>
    {
        o.LedgerName = "ai";
        o.MigrateOnStartup = true;
    });
    j.AddWorker<AiJobs>();
});
using var aiHost = aiBuilder.Build();
await aiHost.StartAsync();
```

## 2. Name the other database beside your own

`AddLedger` registers the `ai` database by its connection, under the name it carries. It belongs to `ai`: `orders` never migrates it, deploys nothing to it and runs no worker on it. Nothing connects at startup.

The lines that matter:

```csharp
j.AddLedger("ai", l => l.UseSqlite(aiDatabase));
```

In `job-in-another-database.cs` (excerpt):

```csharp
ordersBuilder.Services.AddActa(j =>
{
    j.UseSqlite(ordersDatabase, o =>
    {
        o.LedgerName = "orders";
        o.MigrateOnStartup = true;
    });
    j.AddWorker<OrdersJobs>();

    j.AddLedger("ai", l => l.UseSqlite(aiDatabase));
});
using var ordersHost = ordersBuilder.Build();
await ordersHost.StartAsync();

var jobs = ordersHost.Services.GetRequiredService<IJobs>();
var publish = await jobs.CallAsync(OrdersJobs.PublishProduct(new PublishProduct("LAMP-1")));
```

## 3. Start the job there from a handler

`For` takes the name given to `AddLedger`, not a namespace, and answers `IJobs` on that database. Its first call checks the database's schema and name. The enqueue wakes no worker of `ai`: the worker finds the job at its next poll. A retry runs this line again, and the key made from this job's ref answers the job the first attempt started.

The lines that matter:

```csharp
var description = await jobs.For("ai")
    .EnqueueAsync(AiJobs.WriteDescription(new WriteDescription(product.Sku)), o =>
        o.IdempotencyKey($"describe-{ctx.JobRef.Bare}")
    );
```

In `job-in-another-database.cs` (excerpt):

```csharp
[JobNamespace("orders")]
public sealed class PublishProductJob(IJobs jobs)
{
    [Job("publish-product")]
    public async Task<string> Handle(PublishProduct product, JobContext ctx)
    {
        var description = await jobs.For("ai")
            .EnqueueAsync(AiJobs.WriteDescription(new WriteDescription(product.Sku)), o =>
                o.IdempotencyKey($"describe-{ctx.JobRef.Bare}")
            );

        // As text the address keeps `@ai`; a ref in a job's result reads back bare.
        return description.JobRef.ToString();
    }
}
```

## 4. Follow the job in the database that holds it

The ref is addressed to `ai`, so `For("ai")` follows it, and `orders`' own database refuses it.

The lines that matter:

```csharp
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
```

In `job-in-another-database.cs` (excerpt):

```csharp
var jobs = ordersHost.Services.GetRequiredService<IJobs>();
var publish = await jobs.CallAsync(OrdersJobs.PublishProduct(new PublishProduct("LAMP-1")));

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

await ordersHost.StopAsync();
await aiHost.StopAsync();
```

## 5. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/700-topology-and-deployment/709-job-in-another-database
```

Its output must contain:

```text
@ai
[ai] wrote the description of LAMP-1
is addressed to ledger 'ai', and this database is ledger 'orders'.
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- A database `orders` reaches through `AddLedger` belongs to the application that deploys to it. `orders` never migrates it, deploys nothing to it and runs no worker on it: a job enqueued through `For` is one that application deployed, and its workers run it.
- `For` takes a name given to `AddLedger` on a line with a provider, here `l.UseSqlite(...)`. A name not given to `AddLedger`, the name of the host's own database included, throws `ArgumentException`.
- Nothing connects at startup. The first call that connects checks that this build reads the other database's schema and that the database answers to the name. When either check fails, the call throws `InvalidOperationException`, and the next call checks again, so a database deployed or named meanwhile is reached with no restart.
- The enqueue wakes none of the other application's workers. They find the job at their next poll, which an idle worker makes at least every `Advanced.SafetyPollInterval`, 1 second by default.
- A ref the other database hands out is addressed to it (`job_...@ai`), and the host's own database refuses it with `LedgerMismatchException`. A ref in a job's result is stored bare and reads back bare, so the handler returns the address as text.
- A host's `LedgerName` names its database at the host's deploy, a start under `MigrateOnStartup` included, and the database keeps the first name it is given: every ref it hands out carries it, there is no rename, and a host configured with another name is refused. This program's databases are `acta-job-in-another-database-orders.db` and `acta-job-in-another-database-ai.db` in the temp folder; delete them to start over.
- A retry runs the handler again, and its enqueue with it. The idempotency key, built from the handler's own `ctx.JobRef.Bare`, answers the job the first attempt started.
- The names in `[Job("publish-product")]` and `[Job("write-description")]` and the namespaces `"orders"` and `"ai"` are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `WriteDescription` is stored with each job as its input: `orders` writes it and `ai` reads it. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `write-description-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## Check yourself

1. `ai` is stopped when the handler of `orders` enqueues its job. What happens?
   - a) The enqueue throws, since nothing of `ai` answers
   - b) The job is stored in the `ai` database and runs once a worker of `ai` starts
   - c) A worker of `orders` runs the job instead
   - Answer: b. The enqueue writes a row in that database and calls no process of `ai`, so it succeeds while the database answers. `orders` runs no worker on a database it reaches through `AddLedger`, so the job waits for a worker of `ai`, which finds it at its first poll.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/700-topology-and-deployment/709-job-in-another-database/job-in-another-database.cs)

Verified with every Acta release

## Next

- [How to reach two Acta databases through one API](/learn/710-two-databases-one-api.md)
