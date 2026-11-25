# How to write a job that takes no input

A job with no input: a handler with no parameters, enqueued by its generated call.

## 1. Write a handler with no parameters

With no input there is no type to enqueue by, so the job is named by the call the manifest generates for it.

The lines that matter:

```csharp
[Job("heartbeat")]
public static Task Handle()
{
    Console.WriteLine("Heartbeat tick (no input needed).");
    return Task.CompletedTask;
}
```

In `no-input-job.cs` (excerpt):

```csharp
public static class HeartbeatJob
{
    [Job("heartbeat")]
    public static Task Handle()
    {
        Console.WriteLine("Heartbeat tick (no input needed).");
        return Task.CompletedTask;
    }
}
```

## 2. Enqueue it by its generated call

The manifest's generated call names the job; a job without input takes no payload.

The lines that matter:

```csharp
await jobs.EnqueueAsync(NoInputJobJobs.Heartbeat());
```

In `no-input-job.cs` (excerpt):

```csharp
var builder = Host.CreateApplicationBuilder(args);

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.Run<NoInputJobJobs>("no-input-job");
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

await jobs.EnqueueAsync(NoInputJobJobs.Heartbeat());
Console.WriteLine("Enqueued. Worker is running - press Ctrl+C to stop.");

await host.WaitForShutdownAsync();
await host.StopAsync();
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/000-fundamentals/004-no-input-job
```

Its output must contain:

```text
Heartbeat tick (no input needed).
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The name in `[Job("heartbeat")]` and the namespace in `Run<NoInputJobJobs>("no-input-job")` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/000-fundamentals/004-no-input-job/no-input-job.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to pass one plain value as the input](/learn/005-scalar-input.md)
