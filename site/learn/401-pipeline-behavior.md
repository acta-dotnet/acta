# How to wrap every handler in your own middleware

An `IJobPipelineBehavior` wraps every handler call, the way middleware wraps a request.

## 1. Write the behavior around the call to the handler

What stands before `next()` runs before the handler, and what stands after it runs after.

The lines that matter:

```csharp
var sw = Stopwatch.StartNew();
Console.WriteLine($"-> {context.JobName} #{context.JobId} starting");
var result = await next();
Console.WriteLine($"<- {context.JobName} #{context.JobId} done in {sw.ElapsedMilliseconds} ms");
return result;
```

In `pipeline-behavior.cs` (excerpt):

```csharp
// Wraps every handler invocation; first registered is outermost. Resolved per attempt, so it can
// take constructor dependencies (including the scoped JobContext).
public sealed class TimingBehavior : IJobPipelineBehavior
{
    public async ValueTask<JobHandlerOutput> InvokeAsync(
        object request,
        JobContext context,
        JobBehaviorDelegate next,
        CancellationToken ct
    )
    {
        var sw = Stopwatch.StartNew();
        Console.WriteLine($"-> {context.JobName} #{context.JobId} starting");
        var result = await next();
        Console.WriteLine($"<- {context.JobName} #{context.JobId} done in {sw.ElapsedMilliseconds} ms");
        return result;
    }
}
```

## 2. Register the behavior

The first one registered is the outermost.

The lines that matter:

```csharp
j.AddPipelineBehavior<TimingBehavior>();
```

In `pipeline-behavior.cs` (excerpt):

```csharp
var builder = Host.CreateApplicationBuilder(args);

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddPipelineBehavior<TimingBehavior>();
    j.Run<PipelineBehaviorJobs>("pipeline-behavior");
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

await jobs.EnqueueAsync(new GreetUser("Sam"));
Console.WriteLine("Enqueued. Worker is running - press Ctrl+C to stop.");

await host.WaitForShutdownAsync();
await host.StopAsync();
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/400-observability-and-alerts/401-pipeline-behavior
```

Its output must contain:

```text
-> greet-user #
  Hi, Sam!
<- greet-user #
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The name in `[Job("greet-user")]` and the namespace in `Run<PipelineBehaviorJobs>("pipeline-behavior")` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `GreetUser` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `greet-user-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/400-observability-and-alerts/401-pipeline-behavior/pipeline-behavior.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to choose how many events a job records](/learn/407-event-recording.md)
