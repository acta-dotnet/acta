# How to enqueue from a process that runs no worker

A process that only enqueues registers nothing: a job's generated call carries its namespace and job name. `AddWorker<TManifest>()` is the process that executes them.

## 1. Register Acta, and no worker, in the process that only enqueues

Nothing about the jobs is registered: with no `AddWorker` the process starts no claim loop and never runs a handler.

The lines that matter:

```csharp
j.UseLocalDatabase(frontendBuilder.Configuration);
```

In `enqueue-only.cs` (excerpt):

```csharp
// Frontend host: no worker, so no claim loop and no handler runs here. This demo keeps both hosts in one assembly; a
// real frontend references only the shared manifest and contracts. Any process that can reach the same database can
// enqueue.
var frontendBuilder = Host.CreateApplicationBuilder(args);
frontendBuilder.Services.AddActa(j =>
{
    j.UseLocalDatabase(frontendBuilder.Configuration);
});
using var frontendHost = frontendBuilder.Build();
await frontendHost.StartAsync();

Console.WriteLine("Frontend host started: no worker, so no handler runs here.");
```

## 2. Enqueue with the job's generated call

The call names the job and its namespace, so the enqueue needs no registration. The job is a row in the shared database; the worker process claims it from there.

The lines that matter:

```csharp
var handle = await frontendJobs.EnqueueAsync(EnqueueOnlyJobs.WelcomeUser(new WelcomeUser("alice")));
```

In `enqueue-only.cs` (excerpt):

```csharp
Console.WriteLine("Frontend host started: no worker, so no handler runs here.");

var frontendJobs = frontendHost.Services.GetRequiredService<IJobs>();

var handle = await frontendJobs.EnqueueAsync(EnqueueOnlyJobs.WelcomeUser(new WelcomeUser("alice")));
Console.WriteLine($"Frontend enqueued job {handle.JobRef} (action={handle.Action})");

// WaitAsync returns as soon as the worker finishes the job; the frontend reads the same database.
Console.WriteLine("Waiting for worker to drain...");
(await handle.WaitAsync()).ThrowIfFailed();
```

## 3. Run the jobs in the worker process

`AddWorker` is the other side: the process that owns the namespace, claims its jobs, and executes them.

The lines that matter:

```csharp
j.AddWorker<EnqueueOnlyJobs>();
```

In `enqueue-only.cs` (excerpt):

```csharp
// Worker host: owns the namespace - declares its jobs, runs the claim loop, executes them.
var workerBuilder = Host.CreateApplicationBuilder(args);
workerBuilder.Services.AddActa(j =>
{
    j.UseLocalDatabase(workerBuilder.Configuration);
    j.AddWorker<EnqueueOnlyJobs>();
});
using var workerHost = workerBuilder.Build();
await workerHost.StartAsync();

Console.WriteLine("Worker host started: owns the namespace, runs the claim loop.");
```

## 4. The job it acts on

`enqueue-only.cs` (excerpt):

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
dotnet run --project learn/700-topology-and-deployment/701-enqueue-only
```

Its output must contain:

```text
[worker] executed welcome-user for alice
Job status after worker drain: Succeeded
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- `AddWorker<TManifest>()` is what makes a process run handlers. Without it the host is enqueue-only, and it registers nothing: a generated call carries its namespace and job name.
- The name in `[Job("welcome-user")]` and the namespace in `[assembly: JobNamespace("enqueue-only")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `WelcomeUser` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `welcome-user-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/700-topology-and-deployment/701-enqueue-only/enqueue-only.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to run two namespaces in one process](/learn/703-namespaces-in-one-process.md)
