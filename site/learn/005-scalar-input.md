# How to pass one plain value as the input

The input can be one plain value, such as a string or a number, with no record around it.

## 1. Take the plain value as the handler's parameter

The handler's parameter is the job's input. A string, a number or a date needs no record around it.

The lines that matter:

```csharp
[Job("shout")]
public static void Handle(string message) => Console.WriteLine(message.ToUpperInvariant());
```

In `scalar-input.cs` (excerpt):

```csharp
public static class ShoutJob
{
    [Job("shout")]
    public static void Handle(string message) => Console.WriteLine(message.ToUpperInvariant());
}
```

## 2. Enqueue it by its generated call

The generated call names the job, and a plain scalar works as its input; no record needed.

The lines that matter:

```csharp
await jobs.EnqueueAsync(ScalarInputJobs.Shout("durable jobs are simple"));
```

In `scalar-input.cs` (excerpt):

```csharp
using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

await jobs.EnqueueAsync(ScalarInputJobs.Shout("durable jobs are simple"));
Console.WriteLine("Enqueued. Worker is running - press Ctrl+C to stop.");

await host.WaitForShutdownAsync();
await host.StopAsync();
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/000-fundamentals/005-scalar-input
```

Its output must contain:

```text
DURABLE JOBS ARE SIMPLE
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- A scalar is stored as its JSON value: `"hello"`, `42`, `true`. JSON has no NaN or Infinity, so an enqueue of either throws.
- The name in `[Job("shout")]` and the namespace in `[assembly: JobNamespace("scalar-input")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/000-fundamentals/005-scalar-input/scalar-input.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to pass a large file by reference](/learn/025-large-payload-reference.md)
