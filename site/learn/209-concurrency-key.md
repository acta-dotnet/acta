# How to limit how many jobs run at once, and how often they start

A `ConcurrencyKey` on the enqueue lets one job at a time run for that key. `ConcurrencyLimit` on the job gives a key several slots, and `RateLimit` meters how often attempts are admitted.

## 1. Give jobs that must not overlap the same key

Shared concurrency key serializes whole jobs: the key is taken after claim, before the handler; a worker claiming the second job while it's held releases back to Ready (no executor tied up). Contrast 207-run-with-lock, which serializes only a section while the waiter holds its executor.

The lines that matter:

```csharp
var first = await jobs.EnqueueAsync(new RebuildIndex("acme"), o => o.ConcurrencyKey("rebuild:acme"));
var second = await jobs.EnqueueAsync(new RebuildIndex("acme"), o => o.ConcurrencyKey("rebuild:acme"));
```

In `concurrency-key.cs` (excerpt):

```csharp
using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

var first = await jobs.EnqueueAsync(new RebuildIndex("acme"), o => o.ConcurrencyKey("rebuild:acme"));
var second = await jobs.EnqueueAsync(new RebuildIndex("acme"), o => o.ConcurrencyKey("rebuild:acme"));
Console.WriteLine("Enqueued two jobs with the same concurrency key.");
```

## 2. Let several run at once, up to a limit

ConcurrencyLimit is a per-definition policy value, so an operator can raise or lower it on the definitions row without a deploy. Two at a time, whatever the fleet size.

The lines that matter:

```csharp
[Job("reindex-shard", ConcurrencyLimit = 2)]
```

In `concurrency-key.cs` (excerpt):

```csharp
[Job("reindex-shard", ConcurrencyLimit = 2)]
public async Task Handle(ReindexShard input, CancellationToken ct)
{
    var running = Interlocked.Increment(ref _running);
    lock (Gate)
    {
        MostAtOnce = Math.Max(MostAtOnce, running);
    }

    try
    {
        Console.WriteLine($"shard {input.Shard} started");
        await Task.Delay(1000, ct);
        Console.WriteLine($"shard {input.Shard} finished");
    }
    finally
    {
        Interlocked.Decrement(ref _running);
    }
}
```

## 3. Limit how often jobs start

RateLimit is the other admission gate: five admissions a second across the namespace's workers, every execution taking a turn, a retry included. It is metered on the definition name because no RateName was given. Like ConcurrencyLimit it is an operator-overridable policy value on the definitions row.

The lines that matter:

```csharp
[Job("ping-endpoint", RateLimit = "5/s")]
```

In `concurrency-key.cs` (excerpt):

```csharp
public sealed class PingEndpointJob
{
    [Job("ping-endpoint", RateLimit = "5/s")]
    public Task Handle(PingEndpoint input, CancellationToken ct)
    {
        Console.WriteLine($"ping {input.Sequence} at {DateTime.UtcNow:HH:mm:ss.fff}");
        return Task.CompletedTask;
    }
}
```

## 4. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/200-durable-execution/209-concurrency-key
```

Its output must contain:

```text
[acme] rebuild #2 finished
shard 2 finished
shard 3 finished
Most shards running at once: 2, under a limit of 2
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- A key is mutual exclusion, never ordering: an older job can be overtaken while the key stays busy. For one at a time in order, use a lane.
- A job that finds its key full is handed back and re-armed a couple of seconds out. Each such bounce is an execution of its own and adds rows to the timeline.
- A slot is held while an attempt runs, not while the job sleeps or waits. A slot held by a worker that died frees when that worker's lease lapses; recovery reclaims the job after that.
- The names in `[Job("ping-endpoint")]`, `[Job("reindex-shard")]` and `[Job("rebuild-index")]`, and the namespace in `[assembly: JobNamespace("concurrency-key")]`, are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `PingEndpoint` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `ping-endpoint-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## The lab behind it: admission control without a blocked worker

This program is an Engineering Lab: beside the how-to it prints the rows that show what happened, and its notes weigh the design against the alternatives.

### The problem

Two jobs for the same hot resource must not execute together. Taking a lock inside both handlers can
serialize the work, but the loser has already consumed an executor while it waits.

### Common approaches

| Mechanism | Best fit |
| --- | --- |
| `RunWithLockAsync` | A critical section inside a handler |
| `ConcurrencyKey` (+ `ConcurrencyLimit`) | Admission control for the whole execution, one job at a time or N |
| `RateLimit` | Admission control on how often, not how many |
| Lane (`.Lane(...)`, `[Job(Lane = ...)]`) | One job at a time per lane, in enqueue order |
| Queue partitioning | High-volume, stable partition keys |
| Database uniqueness | Preventing duplicate durable records |
| External distributed lock | Coordination beyond Acta's database |

### Why this design

Acta acquires the concurrency-key lease after claim but before handler invocation. A loser is re-armed
`ready` with a short delay and releases its worker. The event reason makes this budget-neutral bounce
visible instead of looking like an application failure.

`[Job(ConcurrencyLimit = N)]` sizes that gate. The key then owns N lock slot leases instead of one, so N
attempts run together and the N+1th bounces the same way. The lab's second handler, `reindex-shard`,
declares a limit of 2 and supplies no enqueue key, so the definition name is the key: a limit alone
throttles the whole definition. The limit is an operator-overridable policy value on the definition row.

`[Job(RateLimit = "N/s")]` is the third gate and meters how often attempts start, which a limit cannot
express: five a second is not the same shape as five at once. The lab's third handler,
`ping-endpoint`, declares "5/s". A job that arrives before its turn is booked the next free instant
and re-arms once at exactly that instant, rather than a crowd re-racing a counter; a turn less than a
quarter second away is waited out in process instead, with no re-arm. `RateName` puts several
definitions of the namespace on one meter; definitions that share one must declare the same rate.

`ConcurrencyKey` provides admission, not ordering. While workers hold valid leases on all of the key's
lock slots (one, unless a limit sizes it), no other job with that namespace and key is admitted; the exclusion is as strong as the lease, which a
heartbeat renews while the handler runs. Admission order is unspecified: under sustained arrivals that
keep a key held, an older job can be repeatedly overtaken, and Acta does not bound its wait. Use it for
exclusive *unordered* work.

### Trade-offs

Contention adds claim/re-arm traffic, and on a key that never goes idle a bounced job can starve. A
bounce returns the job to `ready` with its next run pushed a few seconds out, so at the instant the
key frees the bounced job is not in the claim candidate set at all: a job enqueued later can take the
key ahead of it, and the arrival after that can do the same. Ordering the claim scan differently
cannot repair that, because the starved job is not among the rows being ordered.

The lock is scoped to Acta work in this database; it does not coordinate unrelated applications
unless they share the same protocol.

### Run the experiment

```bash
dotnet run --project learn/200-durable-execution/209-concurrency-key
```

The lab discovers which racing job acquired the key, then inspects the owner and competitor before both
finish.

### Rows to inspect

Run with `--all-columns` to execute the visible `SELECT *` Explore query first. The default Notice
queries select the fields that prove the lesson, and the text below explains their meaning.

`jobs_view` shows the owner executing and the competitor ready without a worker. The lab also descends
one level into the internal `locks` table to reveal the named holder (the key's lock slot rows are its
concurrency rows numbered by slot, and the meter's are the `ping-endpoint` meter row and the waiting jobs'
turn rows), then uses `events_view` to show the `concurrency-key-held` and `rate-limited` reasons. Base tables are implementation detail; use the curated views or `IJobs` for
normal operations.

### Break it

Increase the handler delay and enqueue more jobs with the same key. Watch repeated admission bounces.
Then give each job a different key to see concurrency return.

### When not to use

Not when you need order. `ConcurrencyKey` is the middle one of three, and only the third one orders
anything:

1. **Best-effort serial dispatch under restricted conditions.** One worker process for the namespace,
   `MaxConcurrentExecutors = 1`, equal priority, and jobs that are immediately due. That gives serial
   execution, not strict FIFO: retries, delayed eligibility, priority changes, and operator actions all
   reorder the queue, and Acta does not enforce that only one process runs the namespace, so this is an
   operational promise you keep, not an invariant Acta checks. The claim
   scan orders by priority, then by next-run instant, then by `JobId`; `JobId` is a stable
   tie-breaker within one claim, not a multi-producer FIFO guarantee, because database identities are
   allocation order, not commit order.
2. **Exclusive unordered work.** `ConcurrencyKey`, exactly as this lab shows it.
3. **Strict ordered processing.** A lane: `.Lane("customer-42")` on the enqueue, or
   `[Job(Lane = "...")]` on the definition, runs the lane's jobs one at a time in enqueue order.
   Head-of-line blocking is the price: a failing head retries in place and holds everything behind it,
   so the design needs a poison-item policy.

Use queue partitioning when per-key ordering must scale past one job at a time per lane. Use a unique constraint when the
real invariant is “only one record may exist.” Use an external lock when non-Acta participants must
coordinate too.

### Source trail

- [The related Engineering Lab](https://github.com/acta-dotnet/acta/blob/main/docs/engineering-labs.md)
- [`concurrency-key.cs`](https://github.com/acta-dotnet/acta/blob/main/learn/200-durable-execution/209-concurrency-key/concurrency-key.cs)
- [`ExecutionAdmission.cs`](https://github.com/acta-dotnet/acta/blob/main/src/Acta/Engine/Worker/ExecutionAdmission.cs)
- [`LockEntity.cs`](https://github.com/acta-dotnet/acta/blob/main/src/Acta.SchemaModel/Entities/LockEntity.cs)

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/200-durable-execution/209-concurrency-key/concurrency-key.cs)

Verified with every Acta release

`UseLocalDatabase` and `LearnLab` are helpers of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to keep calls to a partner API under its quota](/learn/226-partner-api-quota.md)
