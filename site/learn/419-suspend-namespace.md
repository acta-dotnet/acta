# How to hold new work out of a namespace during an incident

Suspending a namespace refuses every new job for it and holds its schedules. The jobs it already holds still run, and a resume lets work in again.

## 1. Suspend the namespace, with a reason

From here on no new job is let in. The reason is stored with the event the suspend writes.

The lines that matter:

```csharp
await jobs.Namespaces.SuspendAsync("suspend-namespace", reasonMessage: "incident 1042");
```

In `suspend-namespace.cs` (excerpt):

```csharp
// This job is enqueued before the suspend and is due two seconds later, when the namespace is suspended.
var held = await jobs.ScheduleAsync(new ChargeCard("o-17"), TimeSpan.FromSeconds(2));

await jobs.Namespaces.SuspendAsync("suspend-namespace", reasonMessage: "incident 1042");
var whenSuspended = (await jobs.GetAsync(held))!.Status;
Console.WriteLine($"Enqueued before the suspend, {whenSuspended} when it began, run during it: {(await held.WaitAsync()).Status}");
```

## 2. A new job is refused, and says why

The enqueue throws and stores nothing, so the caller knows at once and can answer its own caller.

The lines that matter:

```csharp
try
{
    await jobs.EnqueueAsync(new ChargeCard("o-18"));
}
catch (EnqueueRejectedException refused)
{
    Console.WriteLine($"Refused: {refused.Reason}");
}
```

In `suspend-namespace.cs` (excerpt):

```csharp
await jobs.Namespaces.SuspendAsync("suspend-namespace", reasonMessage: "incident 1042");
var whenSuspended = (await jobs.GetAsync(held))!.Status;
Console.WriteLine($"Enqueued before the suspend, {whenSuspended} when it began, run during it: {(await held.WaitAsync()).Status}");

try
{
    await jobs.EnqueueAsync(new ChargeCard("o-18"));
}
catch (EnqueueRejectedException refused)
{
    Console.WriteLine($"Refused: {refused.Reason}");
}

await jobs.Namespaces.ResumeAsync("suspend-namespace", reasonMessage: "incident closed");
var after = await jobs.EnqueueAsync(new ChargeCard("o-18"));
Console.WriteLine($"Enqueued after the resume: {(await after.WaitAsync()).Status}");

await host.StopAsync();
```

## 3. Let work in again

A resume lets enqueues in again and frees the namespace's schedules; each schedule's `MisfireStrategy` decides what becomes of the time it missed. The reason is stored with the event the resume writes.

The lines that matter:

```csharp
await jobs.Namespaces.ResumeAsync("suspend-namespace", reasonMessage: "incident closed");
```

In `suspend-namespace.cs` (excerpt):

```csharp
await jobs.Namespaces.ResumeAsync("suspend-namespace", reasonMessage: "incident closed");
var after = await jobs.EnqueueAsync(new ChargeCard("o-18"));
Console.WriteLine($"Enqueued after the resume: {(await after.WaitAsync()).Status}");

await host.StopAsync();
```

## 4. The job it acts on

`suspend-namespace.cs` (excerpt):

```csharp
public static class ChargeCardJob
{
    [Job("charge-card")]
    public static void Handle(ChargeCard charge) { }
}
```

## 5. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/400-observability-and-alerts/419-suspend-namespace
```

Its output must contain:

```text
Enqueued before the suspend, Ready when it began, run during it: Succeeded
Refused: NamespaceSuspended
Enqueued after the resume: Succeeded
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- A suspended namespace refuses every new job: the enqueue throws `EnqueueRejectedException` with the reason `NamespaceSuspended`, and nothing is stored.
- The jobs the namespace already holds still run, the ones waiting on a retry too. To stop those, pause or cancel them: [Cancel a running job from outside](/learn/305-operator-cancel.md).
- A job that is already running may still start a child in the namespace. Only new work from outside is refused.
- The namespace's schedules are held as well, and a trigger by hand is refused. On the resume, each schedule's `MisfireStrategy` decides what the missed time is worth, as it does after downtime.
- Acta's own jobs in the namespace stop too, so its alerts are not delivered and its old jobs are not deleted until the resume.
- Suspending a suspended namespace changes nothing and writes no event. Each suspend and resume that does change something writes one, with its reason.
- Both calls exist over HTTP as well.
- The name in `[Job("charge-card")]` and the namespace in `[assembly: JobNamespace("suspend-namespace")]` are stored with every job, and the namespace is the name the suspend takes. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `ChargeCard` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `charge-card-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## Check yourself

1. A namespace is suspended while it holds two hundred jobs that are ready to run. What happens to them?
   - a) They are cancelled
   - b) They wait until the resume
   - c) They still run: a suspend refuses new work only
   - Answer: c. Pause or cancel the jobs themselves to stop them.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/400-observability-and-alerts/419-suspend-namespace/suspend-namespace.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to control jobs over HTTP](/learn/410-http-api-controls.md)
