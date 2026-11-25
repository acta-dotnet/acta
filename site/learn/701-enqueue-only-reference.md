# How to enqueue from a process that runs no worker

`Reference<TManifest>()` lets a process enqueue a namespace's jobs by type without running a worker for it. `Run<TManifest>()` is the process that executes them.

## 1. Reference the jobs in the process that only enqueues

`Reference` makes the jobs enqueueable by type and starts no claim loop, so this process never runs a handler.

The lines that matter:

```csharp
j.Reference<EnqueueOnlyReferenceJobs>("enqueue-only-reference");
```

In `enqueue-only-reference.cs` (excerpt):

```csharp
frontendBuilder.Services.UseActa(j =>
{
    j.UseLocalDatabase(frontendBuilder.Configuration);
    j.Reference<EnqueueOnlyReferenceJobs>("enqueue-only-reference");
});
using var frontendHost = frontendBuilder.Build();
await frontendHost.StartAsync();

Console.WriteLine("Frontend host started: Reference only - no worker, so no handler runs here.");
```

## 2. Enqueue as usual

The job is a row in the shared database; the worker process claims it from there.

The lines that matter:

```csharp
var handle = await frontendJobs.EnqueueAsync(new WelcomeUser("alice"));
```

In `enqueue-only-reference.cs` (excerpt):

```csharp
Console.WriteLine("Frontend host started: Reference only - no worker, so no handler runs here.");

// Enqueue from the frontend host; it can reach the job type through the reference.
var frontendJobs = frontendHost.Services.GetRequiredService<IJobs>();

var handle = await frontendJobs.EnqueueAsync(new WelcomeUser("alice"));
Console.WriteLine($"Frontend enqueued job {handle.JobRef} (action={handle.Action})");

// WaitAsync returns as soon as the worker finishes the job; the frontend reads the same database.
Console.WriteLine("Waiting for worker to drain...");
await handle.WaitAsync();
```

## 3. Run the jobs in the worker process

`Run` is the other side: the process that owns the namespace, claims its jobs, and executes them.

The lines that matter:

```csharp
j.Run<EnqueueOnlyReferenceJobs>("enqueue-only-reference");
```

In `enqueue-only-reference.cs` (excerpt):

```csharp
// Worker host: owns the namespace - declares its jobs, runs the claim loop, executes them.
var workerBuilder = Host.CreateApplicationBuilder(args);
workerBuilder.Services.UseActa(j =>
{
    j.UseLocalDatabase(workerBuilder.Configuration);
    j.Run<EnqueueOnlyReferenceJobs>("enqueue-only-reference");
});
using var workerHost = workerBuilder.Build();
await workerHost.StartAsync();

Console.WriteLine("Worker host started: owns the namespace, runs the claim loop.");
```

## 4. The job it acts on

`enqueue-only-reference.cs` (excerpt):

```csharp
public static class WelcomeUserJob
{
    [Job("welcome-user")]
    public static void Handle(WelcomeUser input) => Console.WriteLine($"[worker] executed welcome-user for {input.Username}");
}
```

## 5. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/700-topology-and-deployment/701-enqueue-only-reference
```

Its output must contain:

```text
[worker] executed welcome-user for alice
Job status after worker drain: Succeeded
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The name in `[Job("welcome-user")]` and the namespace in `Run<EnqueueOnlyReferenceJobs>("enqueue-only-reference")` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `WelcomeUser` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `welcome-user-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/700-topology-and-deployment/701-enqueue-only-reference/enqueue-only-reference.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to run two namespaces in one process](/learn/703-namespaces-in-one-process.md)
