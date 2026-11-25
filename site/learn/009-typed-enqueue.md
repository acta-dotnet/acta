# How to enqueue by the input's type

`EnqueueAsync` takes the input alone: its type names the job, so there is no name string to get wrong.

## 1. Enqueue the input and let its type pick the job

No job-name string: Acta picks the job from the input type. The handle that comes back carries the job's ref and says whether this call inserted the job.

The lines that matter:

```csharp
var handle = await jobs.EnqueueAsync(new GreetUser("Sam"));
```

In `typed-enqueue.cs` (excerpt):

```csharp
var builder = Host.CreateApplicationBuilder(args);

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.Run<TypedEnqueueJobs>("typed-enqueue");
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

var handle = await jobs.EnqueueAsync(new GreetUser("Sam"));
Console.WriteLine($"Enqueued job {handle.JobRef} ({handle.Action}). Worker is running - press Ctrl+C to stop.");

await host.WaitForShutdownAsync();
await host.StopAsync();
```

## 2. The job it acts on

`typed-enqueue.cs` (excerpt):

```csharp
public static class GreetUserJob
{
    [Job("greet-user")]
    public static void Handle(GreetUser input) => Console.WriteLine($"Hi, {input.Name}!");
}
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/000-fundamentals/009-typed-enqueue
```

Its output must contain:

```text
(Inserted)
Hi, Sam!
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The name in `[Job("greet-user")]` and the namespace in `Run<TypedEnqueueJobs>("typed-enqueue")` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `GreetUser` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `greet-user-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/000-fundamentals/009-typed-enqueue/typed-enqueue.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to enqueue by the job's generated call](/learn/023-job-call.md)
