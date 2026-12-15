# How to charge a card once with the step's idempotency key

Every step body is handed the step, whose idempotency key stays the same across a retry, a crash, a reclaim, and a restart. A payment provider that keeps each result under its key then charges once. The first run is killed after the provider took the charge and before Acta recorded the step; the restarted app sends the same key, and the provider answers with the charge it kept.

## 1. Send the step's key with the charge

The body is handed the step. Its key is the same on every pass until the job resets its state, so the run after a crash sends the key the first run sent, and the provider answers with the charge it kept. Every parameter comes from the job's input, because a provider refuses other parameters under a key it holds. With Stripe the same call is: `await new PaymentIntentService().CreateAsync(options, new RequestOptions { IdempotencyKey = step.IdempotencyKey }, ct)`.

The lines that matter:

```csharp
var charge = await ctx.RunStepAsync("charge-card", async step =>
{
    Console.WriteLine($"[{run.Name}] charge-card sends key {step.IdempotencyKey}");
    var taken = await payments.ChargeAsync(order.Customer, order.AmountCents, order.OrderId, step.IdempotencyKey, ct);
    run.DieOnTheFirstRun("the provider took the charge; the process dies before Acta records the step");
    return taken;
});
```

In `step-idempotency-key.cs` (excerpt):

```csharp
public sealed class ChargeOrderJob(PaymentProvider payments, Shop shop, AppRun run)
{
    // A crash spends an attempt, so the job keeps a retry for the restarted app.
    [Job("charge-order", MaxAttempts = 3)]
    public async Task Handle(ChargeOrder order, JobContext ctx, CancellationToken ct)
    {
        var charge = await ctx.RunStepAsync("charge-card", async step =>
        {
            Console.WriteLine($"[{run.Name}] charge-card sends key {step.IdempotencyKey}");
            var taken = await payments.ChargeAsync(order.Customer, order.AmountCents, order.OrderId, step.IdempotencyKey, ct);
            run.DieOnTheFirstRun("the provider took the charge; the process dies before Acta records the step");
            return taken;
        });

        await ctx.RunStepAsync("record-payment", step => shop.RecordPaymentAsync(step.IdempotencyKey, order.OrderId, charge.Id, ct));

        Console.WriteLine($"[{run.Name}] {order.OrderId} paid with {charge.Id}");
    }
}
```

## 2. Make the step's own write safe to repeat

The payment row keeps this step's key in a unique column, so a repeat of the step writes no second row.

The lines that matter:

```csharp
await ctx.RunStepAsync("record-payment", step => shop.RecordPaymentAsync(step.IdempotencyKey, order.OrderId, charge.Id, ct));
```

In `step-idempotency-key.cs` (excerpt):

```csharp
public sealed class ChargeOrderJob(PaymentProvider payments, Shop shop, AppRun run)
{
    // A crash spends an attempt, so the job keeps a retry for the restarted app.
    [Job("charge-order", MaxAttempts = 3)]
    public async Task Handle(ChargeOrder order, JobContext ctx, CancellationToken ct)
    {
        var charge = await ctx.RunStepAsync("charge-card", async step =>
        {
            Console.WriteLine($"[{run.Name}] charge-card sends key {step.IdempotencyKey}");
            var taken = await payments.ChargeAsync(order.Customer, order.AmountCents, order.OrderId, step.IdempotencyKey, ct);
            run.DieOnTheFirstRun("the provider took the charge; the process dies before Acta records the step");
            return taken;
        });

        await ctx.RunStepAsync("record-payment", step => shop.RecordPaymentAsync(step.IdempotencyKey, order.OrderId, charge.Id, ct));

        Console.WriteLine($"[{run.Name}] {order.OrderId} paid with {charge.Id}");
    }
}
```

## 3. Charge each period in a job of its own

A per-occurrence schedule makes every firing a new job, and the step of a new job has a new key, so each month is charged once, and a retry inside a month charges nothing more.

The lines that matter:

```csharp
[Job("charge-monthly-fee", ScheduledDelivery = ScheduledDelivery.PerOccurrence)]
[Schedule("monthly", "0 0 1 * *")]
public Task<Charge> Handle(JobContext ctx, CancellationToken ct) =>
    ctx.RunStepAsync("charge-fee", step =>
        payments.ChargeAsync("cus_ada", 9_00, $"monthly fee, {ctx.JobRef.Bare}", step.IdempotencyKey, ct)
    );
```

In `step-idempotency-key.cs` (excerpt):

```csharp
public sealed class MonthlyFeeJob(PaymentProvider payments)
{
    [Job("charge-monthly-fee", ScheduledDelivery = ScheduledDelivery.PerOccurrence)]
    [Schedule("monthly", "0 0 1 * *")]
    public Task<Charge> Handle(JobContext ctx, CancellationToken ct) =>
        ctx.RunStepAsync("charge-fee", step =>
            payments.ChargeAsync("cus_ada", 9_00, $"monthly fee, {ctx.JobRef.Bare}", step.IdempotencyKey, ct)
        );
}
```

## 4. Read the key back and count the charges

On SQLite the restarted app takes the killed run's job back at once, and the job's retry sends the key the first run sent. `ListStepsAsync` reads each step's key back, the one to look the charge up by at the provider. `payments` is the program's fake provider and `shop` its own payments table; both are read here to count.

The lines that matter:

```csharp
var order = JobLookup.ByIdempotencyKey(jobNamespace, orderId);
(await jobs.WaitAsync(order)).ThrowIfFailed();
var steps = (await jobs.ListStepsAsync(new ListJobStepsQuery(order))).Items;
var chargeKey = steps.Single(s => s.Name == "charge-card").IdempotencyKey;
var charges = payments.ChargesFor(orderId);
Console.WriteLine($"the retry sent the first run's key: {charges.Single().Key == chargeKey}");
Console.WriteLine($"{orderId}: {charges.Count} charge at the provider, {await shop.PaymentRowsAsync(orderId)} payment row");
```

In `step-idempotency-key.cs` (excerpt):

```csharp
var payments = host.Services.GetRequiredService<PaymentProvider>();
var shop = host.Services.GetRequiredService<Shop>();

var order = JobLookup.ByIdempotencyKey(jobNamespace, orderId);
(await jobs.WaitAsync(order)).ThrowIfFailed();
var steps = (await jobs.ListStepsAsync(new ListJobStepsQuery(order))).Items;
var chargeKey = steps.Single(s => s.Name == "charge-card").IdempotencyKey;
var charges = payments.ChargesFor(orderId);
Console.WriteLine($"the retry sent the first run's key: {charges.Single().Key == chargeKey}");
Console.WriteLine($"{orderId}: {charges.Count} charge at the provider, {await shop.PaymentRowsAsync(orderId)} payment row");
```

## 5. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/200-durable-execution/225-step-idempotency-key
```

Its output must contain:

```text
[first run] the provider took the charge; the process dies before Acta records the step
[provider] a repeat of key
the retry sent the first run's key: True
: 1 charge at the provider, 1 payment row
monthly fee: 2 firings, 2 charges under 2 keys
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- `step.IdempotencyKey` stays the same until the job resets its state: across a retry, a crash, a reclaim, a restart, and a later firing of a permanent job that finishes the step. It is new after `ResetStateAsync`, and after a failed at-most-once step is restarted.
- A provider keeps a result under its key, Stripe for at least 24 hours and failures included. A declined card stays declined under its key, so charging again takes a new step or a new job, not a retry.
- A provider that keeps no keys and can be searched takes the key as a reference of the charge: the body looks the charge up by `step.IdempotencyKey` first and charges only when it finds none.
- A provider refuses other parameters under a key it holds. Build the call from the job's input, never from the clock or a fresh read.
- A key from the business operation stays the stronger choice where one exists: two jobs for one order have two step keys. This program enqueues the order's job under the order's idempotency key, so one order is one job.
- The key has one limit under `ResetStateAsync`: every reset gives the steps after it new keys, so an attempt killed after its reset runs again, resets again, and runs under new keys, and the provider charges twice. A charge in a job that resets its steps needs a business key; a charge per period is a `PerOccurrence` job, as here.
- The step's own database write is safe to repeat when its row keeps `step.IdempotencyKey` in a unique column. A write that cannot be repeated by itself, such as adding to a balance, commits with an insert into a table of applied keys.
- `step.IdempotencyKeyFor("refund")` gives each of several effects in one body a key of its own.
- The key is made from the step's name, so `"charge-card"`, `"record-payment"` and `"charge-fee"` are part of it. Rename `"charge-card"` and the step is a new one with a new key: the provider charges again.
- The names in `[Job("charge-order")]` and `[Job("charge-monthly-fee")]` and the namespace in `[assembly: JobNamespace("step-idempotency-key")]` are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `ChargeOrder` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `charge-order-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).
- With Stripe the charge step's body is `new PaymentIntentService().CreateAsync(options, new RequestOptions { IdempotencyKey = step.IdempotencyKey }, ct)`, with `options` built from the job's input. The stand-in here keeps Stripe's rules, so the program runs with nothing installed.

## Check yourself

1. The first run dies after the provider took the charge and before Acta recorded the step. What does the retry send?
   - a) A new key, since the retry is a later execution
   - b) The key the first run sent, and the provider answers with the charge it kept
   - c) Nothing, since the step is skipped
   - Answer: b. The key is made from the job's UUID, the step's name and the count of the job's state resets, and a retry changes none of them.
2. Two jobs are enqueued for one order, and each charges in a step named `"charge-card"`. How many charges can the provider take?
   - a) One, since the steps share a name
   - b) Two, since each job has its own ref and so each step has its own key
   - c) None, since the provider refuses the second key
   - Answer: b. Enqueue the order's job under the order's idempotency key, as this program does, or charge under a key of the order's own.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/200-durable-execution/225-step-idempotency-key/step-idempotency-key.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to build a checkout that waits for a review and a timer](/learn/201-durable-checkout.md)
