# How to pass typed input to a job

The input is a record: Acta stores it with the job and hands it to the handler as its first parameter.

## 1. Write the input as a record

The input is plain data. Acta serializes it, stores it with the job, and hands it to the handler.

`job-input.cs` (excerpt):

```csharp
public sealed record PrintNameTag(string Name, string Workshop);
```

## 2. Take the record as the handler's first parameter

The handler declares the record as its first parameter, and Acta passes it the stored input on every attempt.

The lines that matter:

```csharp
[Job("print-name-tag")]
public static async Task Handle(PrintNameTag tag, CancellationToken ct)
{
    await Task.Delay(50, ct);
    Console.WriteLine($"Printed name tag: {tag.Name} ({tag.Workshop})");
}
```

In `job-input.cs` (excerpt):

```csharp
public static class PrintNameTagJob
{
    [Job("print-name-tag")]
    public static async Task Handle(PrintNameTag tag, CancellationToken ct)
    {
        await Task.Delay(50, ct);
        Console.WriteLine($"Printed name tag: {tag.Name} ({tag.Workshop})");
    }
}
```

## 3. Enqueue an instance of it

The type of the value picks the job: the handler whose first parameter is a `PrintNameTag`.

The lines that matter:

```csharp
await jobs.EnqueueAsync(new PrintNameTag("Ada", "workshop"));
```

In `job-input.cs` (excerpt):

```csharp
using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

await jobs.EnqueueAsync(new PrintNameTag("Ada", "workshop"));
Console.WriteLine("Enqueued. Worker is running - press Ctrl+C to stop.");

await host.WaitForShutdownAsync();
await host.StopAsync();
```

## 4. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/000-fundamentals/002-job-input
```

Its output must contain:

```text
Printed name tag: Ada (workshop)
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The input is stored inline with the job, up to `Advanced.MaxInlinePayloadBytes`, 1 MiB by default. An enqueue over the cap throws `PayloadTooLargeException` and stores nothing.
- The name in `[Job("print-name-tag")]` and the namespace in `[assembly: JobNamespace("job-input")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `PrintNameTag` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `print-name-tag-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## Check yourself

1. `PrintNameTag` gets a new field. Which change keeps the jobs already stored readable?
   - a) A required field with no default
   - b) An optional field with a default
   - c) A new type for an existing field
   - Answer: b. The stored rows have no value for the new field, so it needs a default. A renamed, removed or retyped field needs a new job name beside the old one.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/000-fundamentals/002-job-input/job-input.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to return a result and wait for it](/learn/003-job-result.md)
