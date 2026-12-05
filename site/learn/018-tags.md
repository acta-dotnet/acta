# How to label jobs so you can find them

Tags are name and value labels set on the enqueue, for filtering and grouping jobs in queries and in the dashboard.

## 1. Tag the job when you enqueue it

A tag is a name and a value stored with the job, for filtering and grouping jobs in queries and on the dashboard.

The lines that matter:

```csharp
var outcome = await jobs.EnqueueAsync(new SendWelcomeEmail("sam@example.com", "Sam"), o =>
    o.Tag("campaign", "spring").Tag("channel", "email")
);
```

In `tags.cs` (excerpt):

```csharp
using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

var outcome = await jobs.EnqueueAsync(new SendWelcomeEmail("sam@example.com", "Sam"), o =>
    o.Tag("campaign", "spring").Tag("channel", "email")
);
Console.WriteLine($"Enqueued job {outcome.JobRef} with tags campaign=spring, channel=email.");

var spring = await jobs.ListAsync(new ListJobsQuery(Tags: [new TagFilter("campaign", "spring")]));
Console.WriteLine($"Found by campaign=spring: {spring.Items.Any(job => job.JobRef == outcome.JobRef)}");
Console.WriteLine("Worker is running - press Ctrl+C to stop.");
```

## 2. Find the jobs that carry a tag

A filter names the tag and the value to match. Several filters in one query must all match.

The lines that matter:

```csharp
var spring = await jobs.ListAsync(new ListJobsQuery(Tags: [new TagFilter("campaign", "spring")]));
```

In `tags.cs` (excerpt):

```csharp
var outcome = await jobs.EnqueueAsync(new SendWelcomeEmail("sam@example.com", "Sam"), o =>
    o.Tag("campaign", "spring").Tag("channel", "email")
);
Console.WriteLine($"Enqueued job {outcome.JobRef} with tags campaign=spring, channel=email.");

var spring = await jobs.ListAsync(new ListJobsQuery(Tags: [new TagFilter("campaign", "spring")]));
Console.WriteLine($"Found by campaign=spring: {spring.Items.Any(job => job.JobRef == outcome.JobRef)}");
Console.WriteLine("Worker is running - press Ctrl+C to stop.");

await host.WaitForShutdownAsync();
await host.StopAsync();
```

## 3. The job it acts on

`tags.cs` (excerpt):

```csharp
public static class WelcomeJob
{
    [Job("send-welcome-email")]
    public static void Handle(SendWelcomeEmail input) => Console.WriteLine($"Sent welcome email to {input.Name} <{input.Email}>");
}
```

## 4. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/000-fundamentals/018-tags
```

Its output must contain:

```text
with tags campaign=spring, channel=email.
Found by campaign=spring: True
Sent welcome email to Sam <sam@example.com>
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The name in `[Job("send-welcome-email")]` and the namespace in `[assembly: JobNamespace("tags")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `SendWelcomeEmail` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `send-welcome-email-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/000-fundamentals/018-tags/tags.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to write a job that takes no input](/learn/004-no-input-job.md)
