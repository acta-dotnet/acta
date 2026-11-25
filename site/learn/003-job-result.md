# How to return a result and wait for it

What the handler returns is stored with the job as its result. `WaitAsync<T>` follows the job to its end and hands the result back, typed.

## 1. Return the result from the handler

What the handler returns is stored with the job as its result.

The lines that matter:

```csharp
[Job("add-numbers")]
public static AddNumbersResult Handle(AddNumbers input) => new(input.Left + input.Right);
```

In `job-result.cs` (excerpt):

```csharp
public static class AddNumbersJob
{
    [Job("add-numbers")]
    public static AddNumbersResult Handle(AddNumbers input) => new(input.Left + input.Right);
}
```

## 2. Wait for the job and read its result

WaitAsync follows the job to its terminal state and carries the typed result.

The lines that matter:

```csharp
var result = (await handle.WaitAsync<AddNumbersResult>()).ValueOrThrow();
Console.WriteLine($"2 + 3 = {result.Sum}");
```

In `job-result.cs` (excerpt):

```csharp
var builder = Host.CreateApplicationBuilder(args);

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.Run<JobResultJobs>("job-result");
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

var handle = await jobs.EnqueueAsync(new AddNumbers(2, 3));

var result = (await handle.WaitAsync<AddNumbersResult>()).ValueOrThrow();
Console.WriteLine($"2 + 3 = {result.Sum}");

await host.StopAsync();
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/000-fundamentals/003-job-result
```

Its output must contain:

```text
2 + 3 = 5
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The name in `[Job("add-numbers")]` and the namespace in `Run<JobResultJobs>("job-result")` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `AddNumbers` is stored with each job as its input, and `AddNumbersResult` as its result. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `add-numbers-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/000-fundamentals/003-job-result/job-result.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to use your own services in a handler](/learn/007-dependency-injection.md)
