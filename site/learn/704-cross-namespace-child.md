# How to start a child job in another namespace

A parent starts a child in another worker's namespace and waits across the boundary.

## 1. Declare the billing namespace in its own project

The assembly attribute names one namespace for every job in its project, so the billing jobs live in a class library that the program references. The generator names the library's manifest `BillingJobs` after its namespace. Two namespaces in one project take the attribute on a class instead, as 703 shows.

The lines that matter:

```csharp
[assembly: JobNamespace("billing")]
```

In `Billing/BillingJobs.cs` (excerpt):

```csharp
[assembly: JobNamespace("billing")]
namespace Acta.Learn.CrossNamespaceChild.Billing;
```

## 2. Run a worker for each namespace

A child can target any registered namespace: the parent's wait is released when the child finishes, whichever namespace ran it.

The lines that matter:

```csharp
j.AddWorker<StorefrontJobs>();
j.AddWorker<BillingJobs>();
```

In `cross-namespace-child.cs` (excerpt):

```csharp
var builder = Host.CreateApplicationBuilder(args);

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);

    j.AddWorker<StorefrontJobs>();
    j.AddWorker<BillingJobs>();
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();
```

## 3. Start the child with its generated call

`BillingJobs.ChargePayment` carries the namespace and the job name, so the parent names neither. The first argument is the child's name: on a re-entry the same name finds the child already enqueued, so it is sent once.

The lines that matter:

```csharp
var charge = await ctx.EnqueueChildAsync("charge", BillingJobs.ChargePayment(new(order.OrderId, order.Amount)));
```

In `cross-namespace-child.cs` (excerpt):

```csharp
public sealed class OrderJobs
{
    [Job("place-order")]
    public async Task<OrderConfirmation> Handle(PlaceOrder order, JobContext ctx)
    {
        var charge = await ctx.EnqueueChildAsync("charge", BillingJobs.ChargePayment(new(order.OrderId, order.Amount)));

        var outcome = await ctx.WaitChildAsync(charge);
        if (!outcome.Succeeded)
        {
            await ctx.FailAsync($"billing declined ({outcome.Status}); see the child's job events for the reason");
        }

        var receipt = await ctx.GetChildResultAsync<PaymentReceipt>(charge);
        return new OrderConfirmation(order.OrderId, receipt.TransactionId);
    }
}
```

## 4. Wait for the child and read its result

The parent waits without holding a worker. A child that did not succeed ends the parent for good, with a reason an operator can read; otherwise the child's result reads typed.

The lines that matter:

```csharp
var outcome = await ctx.WaitChildAsync(charge);
if (!outcome.Succeeded)
{
    await ctx.FailAsync($"billing declined ({outcome.Status}); see the child's job events for the reason");
}

var receipt = await ctx.GetChildResultAsync<PaymentReceipt>(charge);
```

In `cross-namespace-child.cs` (excerpt):

```csharp
public sealed class OrderJobs
{
    [Job("place-order")]
    public async Task<OrderConfirmation> Handle(PlaceOrder order, JobContext ctx)
    {
        var charge = await ctx.EnqueueChildAsync("charge", BillingJobs.ChargePayment(new(order.OrderId, order.Amount)));

        var outcome = await ctx.WaitChildAsync(charge);
        if (!outcome.Succeeded)
        {
            await ctx.FailAsync($"billing declined ({outcome.Status}); see the child's job events for the reason");
        }

        var receipt = await ctx.GetChildResultAsync<PaymentReceipt>(charge);
        return new OrderConfirmation(order.OrderId, receipt.TransactionId);
    }
}
```

## 5. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/700-topology-and-deployment/704-cross-namespace-child
```

Its output must contain:

```text
EUR for order-7
order finished: OrderConfirmation { OrderId = order-7, TransactionId = tx-order-7 }
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- `"charge"` is how `place-order` finds the payment it already started in the other namespace. A renamed child is new work: the payment is charged again.
- A parent and its children are each stored under their own job name. The names in `[Job("place-order")]` and `[Job("charge-payment")]` and the namespaces `"storefront"` and `"billing"` are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `PlaceOrder` is stored with each job as its input, and `OrderConfirmation` as its result. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `place-order-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/tree/main/learn/700-topology-and-deployment/704-cross-namespace-child)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to enqueue many independent jobs from a handler](/learn/601-fan-out.md)
