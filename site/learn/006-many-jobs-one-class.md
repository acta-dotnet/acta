# How to keep several jobs in one class

A class can hold several `[Job]` methods. Each is a job of its own, with its own generated call.

## 1. Put the jobs in one class

Each [Job] method in a class registers independently, under the name in its attribute.

The lines that matter:

```csharp
[Job("shout")]
public static void Shout(string text) => Console.WriteLine(text.ToUpperInvariant());

[Job("double-it")]
public static void Double(int n) => Console.WriteLine(n * 2);

[Job("halve")]
public static void Halve(double x) => Console.WriteLine(x / 2);
```

In `many-jobs-one-class.cs` (excerpt):

```csharp
public static class TextAndMath
{
    [Job("shout")]
    public static void Shout(string text) => Console.WriteLine(text.ToUpperInvariant());

    [Job("double-it")]
    public static void Double(int n) => Console.WriteLine(n * 2);

    [Job("halve")]
    public static void Halve(double x) => Console.WriteLine(x / 2);
}
```

## 2. Enqueue each job by its own call

Each [Job] method gets its own generated call, named after the job.

The lines that matter:

```csharp
await jobs.EnqueueAsync(ManyJobsOneClassJobs.Shout("acta"));
await jobs.EnqueueAsync(ManyJobsOneClassJobs.DoubleIt(21));
await jobs.EnqueueAsync(ManyJobsOneClassJobs.Halve(9.0));
```

In `many-jobs-one-class.cs` (excerpt):

```csharp
using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

await jobs.EnqueueAsync(ManyJobsOneClassJobs.Shout("acta"));
await jobs.EnqueueAsync(ManyJobsOneClassJobs.DoubleIt(21));
await jobs.EnqueueAsync(ManyJobsOneClassJobs.Halve(9.0));
Console.WriteLine("Enqueued 3 jobs. Worker is running - press Ctrl+C to stop.");

await host.WaitForShutdownAsync();
await host.StopAsync();
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/000-fundamentals/006-many-jobs-one-class
```

Its output must contain:

```text
ACTA
42
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- `[Job]` goes on a method, and the method owns the job's identity. The class is there for organization and for the services its constructor takes.
- The names in `[Job("shout")]`, `[Job("double-it")]` and `[Job("halve")]`, and the namespace in `[assembly: JobNamespace("many-jobs-one-class")]`, are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/000-fundamentals/006-many-jobs-one-class/many-jobs-one-class.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to read a job's status](/learn/012-read-status.md)
