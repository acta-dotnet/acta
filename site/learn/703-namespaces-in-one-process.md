# How to run two namespaces in one process

Each `AddWorker` starts a worker for one namespace. Two of them in one process share the process and the database, and never each other's jobs.

## 1. Give a class its namespace

A class may declare the namespace its jobs run in. The namespace gets a manifest of its own, named for it: `OrdersJobs`.

`namespaces-in-one-process.cs` (excerpt):

```csharp
[JobNamespace("orders")]
public static class ProcessOrderJob
{
    [Job("process-order")]
    public static void Handle(ProcessOrder input) => Console.WriteLine($"processed {input.OrderId}");
}
```

## 2. Give the next class another

The payment jobs run in `payments`, with a manifest of their own, `PaymentsJobs`. A job name is unique within its namespace.

`namespaces-in-one-process.cs` (excerpt):

```csharp
[JobNamespace("payments")]
public static class ChargePaymentJob
{
    [Job("charge-payment")]
    public static void Handle(ChargePayment input) => Console.WriteLine($"charged {input.OrderId}");
}
```

## 3. Run a worker for each namespace

Each AddWorker starts an independent worker owning a distinct namespace (own claim loop, lease identity, heartbeat); they share process and database but never each other's jobs.

The lines that matter:

```csharp
j.AddWorker<OrdersJobs>();
j.AddWorker<PaymentsJobs>();
```

In `namespaces-in-one-process.cs` (excerpt):

```csharp
var builder = Host.CreateApplicationBuilder(args);

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);

    j.AddWorker<OrdersJobs>();
    j.AddWorker<PaymentsJobs>();
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();
```

## 4. Enqueue with the generated calls

A generated call carries its namespace and job name, so nothing names a namespace at the enqueue. Each job runs on the worker that owns its namespace.

The lines that matter:

```csharp
await jobs.EnqueueAsync(OrdersJobs.ProcessOrder(new ProcessOrder($"order-{i}")));
await jobs.EnqueueAsync(PaymentsJobs.ChargePayment(new ChargePayment($"order-{i}")));
```

In `namespaces-in-one-process.cs` (excerpt):

```csharp
var jobs = host.Services.GetRequiredService<IJobs>();

for (var i = 1; i <= 3; i++)
{
    await jobs.EnqueueAsync(OrdersJobs.ProcessOrder(new ProcessOrder($"order-{i}")));
    await jobs.EnqueueAsync(PaymentsJobs.ChargePayment(new ChargePayment($"order-{i}")));
}

Console.WriteLine("Enqueued 3 orders and 3 payments. Both workers drain in parallel - Ctrl+C to stop.");

await host.WaitForShutdownAsync();
await host.StopAsync();
```

## 5. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/700-topology-and-deployment/703-namespaces-in-one-process
```

Its output must contain:

```text
processed order-1
processed order-2
processed order-3
charged order-1
charged order-2
charged order-3
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- A worker claims only the jobs of its own namespace. One `AddWorker` owns one namespace, and a namespace's name is permanent: jobs, schedules and keys are stored under it and there is no rename.
- The names in `[Job("process-order")]` and `[Job("charge-payment")]` and the namespaces `"orders"` and `"payments"` are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `ProcessOrder` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `process-order-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/700-topology-and-deployment/703-namespaces-in-one-process/namespaces-in-one-process.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to restart a crashed app on SQLite and get its work back](/learn/706-sqlite-restart.md)
