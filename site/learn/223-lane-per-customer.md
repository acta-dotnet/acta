# How to apply each customer's commands in order while other customers keep moving

A lane runs its jobs one at a time, in enqueue order. A lane per customer keeps each customer's commands in order and lets the customers run side by side.

## 1. Name the customer's lane when you enqueue

The jobs of one lane run one at a time, in the order they were enqueued. Each customer has a lane of its own, so a slow command holds back that customer's next commands and nobody else's.

The lines that matter:

```csharp
commands.Add(await jobs.EnqueueAsync(new ApplyCommand(customer, number), o => o.Lane($"customer-{customer}")));
```

In `lane-per-customer.cs` (excerpt):

```csharp
var commands = new List<JobHandle>();
foreach (var number in new[] { 1, 2, 3 })
{
    foreach (var customer in customers)
    {
        commands.Add(await jobs.EnqueueAsync(new ApplyCommand(customer, number), o => o.Lane($"customer-{customer}")));
    }
}
```

## 2. Let the first command be the slow one

Each customer's first command takes the longest. Without the lane the second and the third would be applied before it.

The lines that matter:

```csharp
await Task.Delay(command.Number == 1 ? 400 : 50, ct);
```

In `lane-per-customer.cs` (excerpt):

```csharp
public static class ApplyCommandJob
{
    [Job("apply-command")]
    public static async Task Handle(ApplyCommand command, CancellationToken ct)
    {
        Applied.Started();
        await Task.Delay(command.Number == 1 ? 400 : 50, ct);
        Applied.Finished(command);
    }
}
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/200-durable-execution/223-lane-per-customer
```

Its output must contain:

```text
customer a applied: 1, 2, 3
customer b applied: 1, 2, 3
customers side by side: yes
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- One job of a lane runs at a time, in enqueue order. The jobs behind the head read `blocked` until it finishes: succeeded, failed on its last attempt, or cancelled.
- A failing head keeps retrying in place and holds the lane. A paused head holds it until it is resumed.
- A head whose worker died holds the lane until recovery reclaims it: three to about seven minutes at the default heartbeat.
- A lane is order, not a condition: the next job runs after a failed or a cancelled head too.
- A lane orders jobs, it does not stop code: after a cancel or a recovery the next attempt or job can start while the old handler is still finishing, so keep outside effects idempotent.
- `[Job("sync-orders", Lane = "orders")]` on a definition puts every job of that definition in one lane.
- A concurrency key keeps jobs from overlapping and promises no order: an older job can be overtaken while the key is busy. [Limit how many jobs run at once for one key](/learn/209-concurrency-key.md) shows it.
- The name in `[Job("apply-command")]` and the namespace in `[assembly: JobNamespace("lane-per-customer")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `ApplyCommand` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `apply-command-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## Check yourself

1. Customer a's first command fails and is retried. What happens to a's second command meanwhile?
   - a) It runs, since the first one is not running right now
   - b) It stays blocked until the first one finishes
   - c) It is cancelled
   - Answer: b. A failing head keeps retrying in place and holds its lane, so the order holds across retries. Customer b's lane is not touched by it.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/200-durable-execution/223-lane-per-customer/lane-per-customer.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to inspect a job from the command line](/learn/021-jobs-cli.md)
