# How to change a job's retry settings without a deploy

What `[Job(...)]` declares is the default. `jobs.Definitions` reads the settings a job runs under and overrides one of them in the database, and the running workers take the change with no restart.

## 1. Read the settings the job runs under

A definition is a job's settings as the database holds them: what the code declared, what an operator overrode, and the value in effect. Its version guards the edit below against someone else's.

The lines that matter:

```csharp
var definition = await jobs.Definitions.GetAsync("override-job-policy", "sync-inventory");
```

In `override-job-policy.cs` (excerpt):

```csharp
// The partner refuses the first three calls for a warehouse, and the code allows two attempts.
var before = await jobs.EnqueueAsync(new SyncInventory("warehouse-a"));
var failed = await before.WaitAsync();
Console.WriteLine($"Before: {failed.Status} after {(await jobs.GetAsync(before))!.ExecutionNumber} executions");

var definition = await jobs.Definitions.GetAsync("override-job-policy", "sync-inventory");
```

## 2. Override one setting

The override set replaces the one before it, so this call leaves `MaxAttempts` overridden and nothing else. The reason is stored with the event the change writes.

The lines that matter:

```csharp
var changed = await jobs.Definitions.UpdateOverridesAsync(
    "override-job-policy",
    "sync-inventory",
    definition!.Version,
    new DefinitionPolicyOverrides(MaxAttempts: 5),
    reasonMessage: "the partner is flaky this week"
);
```

In `override-job-policy.cs` (excerpt):

```csharp
var definition = await jobs.Definitions.GetAsync("override-job-policy", "sync-inventory");

var changed = await jobs.Definitions.UpdateOverridesAsync(
    "override-job-policy",
    "sync-inventory",
    definition!.Version,
    new DefinitionPolicyOverrides(MaxAttempts: 5),
    reasonMessage: "the partner is flaky this week"
);
definition = await jobs.Definitions.GetAsync("override-job-policy", "sync-inventory");
Console.WriteLine($"MaxAttempts {definition!.MaxAttempts} in the code, {definition.MaxAttemptsEffective} in effect ({changed.Action})");
```

## 3. Take the override back

An empty set clears every override, and the job runs under the code's values again.

The lines that matter:

```csharp
await jobs.Definitions.UpdateOverridesAsync(
    "override-job-policy",
    "sync-inventory",
    definition.Version,
    new DefinitionPolicyOverrides(),
    reasonMessage: "the partner is stable again"
);
```

In `override-job-policy.cs` (excerpt):

```csharp
var after = await jobs.EnqueueAsync(new SyncInventory("warehouse-b"));
var succeeded = await after.WaitAsync();
Console.WriteLine($"After: {succeeded.Status} on execution {(await jobs.GetAsync(after))!.ExecutionNumber}");

await jobs.Definitions.UpdateOverridesAsync(
    "override-job-policy",
    "sync-inventory",
    definition.Version,
    new DefinitionPolicyOverrides(),
    reasonMessage: "the partner is stable again"
);
definition = await jobs.Definitions.GetAsync("override-job-policy", "sync-inventory");
Console.WriteLine($"Cleared: MaxAttempts {definition!.MaxAttemptsEffective} in effect");

await host.StopAsync();
```

## 4. The job it acts on

`override-job-policy.cs` (excerpt):

```csharp
public sealed class SyncInventoryJob(FakePartner partner)
{
    [Job("sync-inventory", MaxAttempts = 2, Backoff = "0s")]
    public Task Handle(SyncInventory sync, CancellationToken ct)
    {
        partner.Send(sync.Warehouse);
        return Task.CompletedTask;
    }
}
```

## 5. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/400-observability-and-alerts/418-override-job-policy
```

Its output must contain:

```text
Before: Failed after 2 executions
MaxAttempts 2 in the code, 5 in effect (Applied)
After: Succeeded on execution 4
Cleared: MaxAttempts 2 in effect
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- An override can change a job's attempts, backoff, execution timeout, deadline, retention, alert settings, event recording, priority, concurrency limit and rate limit. The same call is on the dashboard and over HTTP.
- The call replaces the whole override set. A field it leaves out is cleared, and an empty set clears them all.
- The definition's version guards the edit: a call that carries an older version than the stored one is refused, so two operators cannot overwrite each other unseen.
- Workers pick the change up on their next heartbeat, 45 seconds by default. This program sets one second so its run is short; every worker of a namespace must use the same `Advanced.HeartbeatInterval`.
- An override changes what happens next. A job that had already failed stays failed until someone restarts it: [Restart a failed job and keep its history](/learn/310-operator-restart.md).
- An override of priority or event recording reaches the jobs enqueued after it, since both are copied onto a job when it is enqueued. A permanent job, the one job a schedule fires again and again, takes new event recording at once, and a new priority at once when it is Idle.
- The name in `[Job("sync-inventory")]` and the namespace in `[assembly: JobNamespace("override-job-policy")]` are stored with every job, and they are how the call finds the definition. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `SyncInventory` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `sync-inventory-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## Check yourself

1. A job has `MaxAttempts` and `Backoff` overridden. An operator sends `new DefinitionPolicyOverrides(MaxAttempts: 8)`. What is the backoff now?
   - a) The overridden backoff: the call changed attempts only
   - b) The backoff the code declares: the call replaced the whole set
   - c) None: the job retries at once
   - Answer: b. A field the call leaves out is cleared.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/400-observability-and-alerts/418-override-job-policy/override-job-policy.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to hold new work out of a namespace during an incident](/learn/419-suspend-namespace.md)
