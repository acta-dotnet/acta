# How to build a checkout that waits for a review and a timer

One handler reads top to bottom as a checkout: wait for a fraud review, reserve, charge, wait out a settlement window, send the receipt. Each stage is a signal, a step, a variable, or a timer that survives a restart.

## 1. Wait for the review before anything is charged

No thread or executor waits here. Acta stores the signal checkpoint, releases the lease, and re-enters this handler from the top after another actor raises the signal. `CancelAsync` ends the handler there, so the lines after it run only for an approved order.

The lines that matter:

```csharp
var decision = await context.WaitSignalAsync<FraudDecision>("fraud-review", ct);
if (decision is not { Approved: true })
{
    await context.CancelAsync($"fraud review rejected by {decision?.Reviewer}", ct);
}
```

In `Checkout.cs` (excerpt):

```csharp
var decision = await context.WaitSignalAsync<FraudDecision>("fraud-review", ct);
if (decision is not { Approved: true })
{
    await context.CancelAsync($"fraud review rejected by {decision?.Reviewer}", ct);
}

// Deliberately ordinary, repeat-safe diagnostic code: it runs after the signal replay and
// again after the timer replay. External side effects belong in idempotent durable steps.
Console.WriteLine($"[{order.OrderId}] approval observed by handler; reviewer={decision!.Reviewer}");
```

## 2. Put each outside call in a step

Normal durable steps replay completed outcomes, but an in-flight body can run again after a crash. These simulated external calls therefore carry stable idempotency keys. A real inventory, payment, or mail service must persist and honor the same contract.

The lines that matter:

```csharp
await context.RunStepAsync(
    "reserve-inventory",
    async innerCt =>
    {
        await Task.Delay(150, innerCt);
        Console.WriteLine($"[{order.OrderId}] inventory request: idempotency-key=reservation:{order.OrderId}");
    },
    ct
);

var charge = await context.RunStepAsync(
    "charge-card",
    async innerCt =>
    {
        await Task.Delay(150, innerCt);
        Console.WriteLine($"[{order.OrderId}] payment request: idempotency-key=payment:{order.OrderId}");
        return new ChargeResult($"ch_{order.OrderId}");
    },
    ct
);
```

In `Checkout.cs` (excerpt):

```csharp
await context.RunStepAsync(
    "reserve-inventory",
    async innerCt =>
    {
        await Task.Delay(150, innerCt);
        Console.WriteLine($"[{order.OrderId}] inventory request: idempotency-key=reservation:{order.OrderId}");
    },
    ct
);

var charge = await context.RunStepAsync(
    "charge-card",
    async innerCt =>
    {
        await Task.Delay(150, innerCt);
        Console.WriteLine($"[{order.OrderId}] payment request: idempotency-key=payment:{order.OrderId}");
        return new ChargeResult($"ch_{order.OrderId}");
    },
    ct
);

var chargeId = await context.GetOrSetVariableAsync("charge-id", () => charge.ChargeId, ct);

await context.SleepAsync("settlement-delay", TimeSpan.FromSeconds(5), "simulated settlement window", ct);
```

## 3. Keep a value in a variable

Get-or-set demonstrates that the variable row is read, not rewritten, on handler re-entry.

The lines that matter:

```csharp
var chargeId = await context.GetOrSetVariableAsync("charge-id", () => charge.ChargeId, ct);
```

In `Checkout.cs` (excerpt):

```csharp
var chargeId = await context.GetOrSetVariableAsync("charge-id", () => charge.ChargeId, ct);

await context.SleepAsync("settlement-delay", TimeSpan.FromSeconds(5), "simulated settlement window", ct);
```

## 4. Wait out the settlement window with a named timer

The named timer stores an intention in SQL. It does not preserve a process-local continuation.

The lines that matter:

```csharp
await context.SleepAsync("settlement-delay", TimeSpan.FromSeconds(5), "simulated settlement window", ct);
```

In `Checkout.cs` (excerpt):

```csharp
var chargeId = await context.GetOrSetVariableAsync("charge-id", () => charge.ChargeId, ct);

await context.SleepAsync("settlement-delay", TimeSpan.FromSeconds(5), "simulated settlement window", ct);
```

## 5. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/200-durable-execution/201-durable-checkout
```

Its output must contain:

```text
fraud-review raised: approved
approval observed by handler; reviewer=alice
receipt request for ch_order-
4. Done - one identity completed through three handler entries
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- `"reserve-inventory"`, `"charge-card"` and `"send-receipt"` are the keys to each step's stored result. Rename `"charge-card"` and a checkout that already charged the card charges it again.
- `"fraud-review"` and `"settlement-delay"` name the signal and the timer a checkout waits on. A renamed one is a different signal or timer, so let the waiting checkouts finish first.
- `"charge-id"` is the key to a stored value. A renamed variable reads as absent.
- A job that waits for a signal or a timer can stay stored for days. The name in `[Job("checkout")]` is stored with every job. Treat it as permanent once jobs exist under it: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `Checkout` is stored with each job as its input, and `CheckoutResult` as its result. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `checkout-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## The lab behind it: the schema is the runtime

This program is an Engineering Lab: beside the how-to it prints the rows that show what happened, and its notes weigh the design against the alternatives.

### The problem

A checkout crosses inventory, payment, human review, a time boundary, and notification. A process can
stop between any two instructions. Retrying a handler does not by itself say which work may repeat,
what the checkout is waiting for, or how an operator can prove what happened.

### Common approaches

- Keep the continuation in memory and lose it when the process stops.
- Put flags in an application table and build a state-machine runner around them.
- Replay everything and require every external system to honor an idempotency key.
- Adopt a workflow engine with a separate state model and operating surface.
- Use a distributed transaction where every participant genuinely supports one.

### Why this design

Acta gives one checkout identity several explicit relational facts: completed step outcomes, a durable
variable, a signal latch, a timer, a terminal result, and an append-only event ledger. The worker uses
those same facts to execute the job, while operators use curated views to understand it.

The job and job-state rows are deliberately split. Stable identity and input stay on `jobs`; frequently
updated status, scheduling, counters, and worker ownership live on the smaller `jobs_state` row.

### Trade-offs

The handler re-enters from the top after each durable wait. Completed steps replay their stored outcome,
but a normal step body can still run again if the process dies after its external side effect and before
Acta records completion. The example therefore passes stable idempotency keys to its simulated external
systems. A real inventory, payment, or mail API must persist and honor those keys.

Every named step and checkpoint is also a durable contract and an additional row. This is more explicit
and inspectable than a process-local continuation, but it is not free and it is not exactly-once execution.

### Run the experiment

```bash
dotnet run --project learn/200-durable-execution/201-durable-checkout
```

The program creates one uniquely scoped checkout, holds it long enough to inspect the enqueue state,
then walks automatically through four snapshots:

1. Enqueued but not yet executed.
2. Suspended on fraud review with no worker lease.
3. Waiting on a durable settlement timer with no worker lease.
4. Done, with steps, checkpoints, result, split job and job-state rows, and events visible.

Use `--brief` to skip row output. Use `--all-columns` to add the complete `jobs_view` record at the
fraud-review boundary.

### Rows to inspect

The default Notice queries select only the fields that prove each claim. With `--all-columns`, the lab
first runs this explicit Explore query:

```sql
SELECT *
FROM jobs_view
WHERE job_id = @jobId;
```

The program primarily queries `jobs_view`, `steps_view`, `checkpoints_view`, and `events_view`. It goes
one level deeper only to compare `jobs` with `jobs_state` and to show the result stored on the `jobs_state` row. Those
base tables explain Acta's design; applications should normally use `IJobs`, and operational tooling
should prefer the curated views. Base tables are not the storage compatibility contract.

Notice that `execution_number` reaches three while every step keeps the one outcome it recorded. The
plain approval log appears twice because signal and timer recovery both re-enter the handler; the
completed step bodies are replay-skipped after their outcomes have been recorded.

### Break it

Reject the fraud review:

```bash
dotnet run --project learn/200-durable-execution/201-durable-checkout -- --reject
```

The same signal mechanism now ends the checkout as `cancelled`. The review runs before inventory and
payment, so the resulting rows prove that nothing was reserved or charged: no step, timer, or terminal
result was created.

This lab does not stage a process kill. Use [`220-at-most-once-step`](/learn/220-at-most-once-step.md) for the
ambiguous side-effect crash window and [`705-worker-crash-recovery`](/learn/705-worker-crash-recovery.md)
for lease expiry and takeover by another worker.

### When not to use

Use a database transaction when all work is local and atomic. A short idempotent background action does
not need this many durable facts. Prefer an external workflow engine when non-developers must author large,
versioned processes or cross-system orchestration is itself the product.

### Source trail

- [The Engineering Labs](https://github.com/acta-dotnet/acta/blob/main/docs/engineering-labs.md)
- [`Checkout.cs`](https://github.com/acta-dotnet/acta/blob/main/learn/200-durable-execution/201-durable-checkout/Checkout.cs)
- [`JobContext.cs`](https://github.com/acta-dotnet/acta/blob/main/src/Acta/Handlers/JobContext.cs)
- [`JobEntity.cs`](https://github.com/acta-dotnet/acta/blob/main/src/Acta/Domain/Entities/JobEntity.cs)
- [`JobStateEntity.cs`](https://github.com/acta-dotnet/acta/blob/main/src/Acta/Domain/Entities/JobStateEntity.cs)
- [`CheckpointEntity.cs`](https://github.com/acta-dotnet/acta/blob/main/src/Acta/Domain/Entities/CheckpointEntity.cs)
- [`StepEntity.cs`](https://github.com/acta-dotnet/acta/blob/main/src/Acta/Domain/Entities/StepEntity.cs)

[View complete source on GitHub](https://github.com/acta-dotnet/acta/tree/main/learn/200-durable-execution/201-durable-checkout)

Verified with every Acta release

`UseLocalDatabase` and `LearnLab` are helpers of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to report how far along a job is](/learn/208-progress.md)
