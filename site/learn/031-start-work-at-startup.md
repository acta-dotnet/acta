# How to start work when the app starts

A hosted service enqueues the job as the app starts. A key for the day makes every later start that day answer the first one's job, so a restart, or ten instances starting together, import the catalogue once.

## 1. Enqueue from a hosted service, under a key for the day

`PerDay` puts the day, in UTC, into the key. The first start of the day makes the job, and every other start that day gets that job back. Tomorrow's first start makes a new one.

`start-work-at-startup.cs` (excerpt):

```csharp
public sealed class ImportAtStartup(IJobs jobs) : IHostedService
{
    public async Task StartAsync(CancellationToken ct)
    {
        var job = await jobs.EnqueueAsync(
            StartWorkAtStartupJobs.ImportCatalogue(),
            o => o.IdempotencyKey(IdempotencyKey.PerDay("import-catalogue", "startup")),
            ct
        );
        Console.WriteLine($"This start asked for the import: {job.Action}");
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
```

## 2. Register it after Acta

Hosted services start in the order they were added. Acta's own come with `UseActa`, so by the time this one runs, the database has been checked and the job is known.

The lines that matter:

```csharp
builder.Services.AddHostedService<ImportAtStartup>();
```

In `start-work-at-startup.cs` (excerpt):

```csharp
builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<StartWorkAtStartupJobs>();
});

builder.Services.AddHostedService<ImportAtStartup>();

using var host = builder.Build();
await host.StartAsync();
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/000-fundamentals/031-start-work-at-startup
```

Its output must contain:

```text
Imported the catalogue
This start asked for the import: Deduplicated
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- Every instance of the app runs the startup line, and so does every restart. Without a key, each one makes a job of its own.
- `IdempotencyKey.PerDay` puts the day, counted in UTC, into the key: one job a day, however often the app starts. `PerHour` does the same for an hour. A key with no period in it holds for as long as its job is kept.
- A start that finds the day's job gets that job back, whatever state it is in. A job that failed this morning is not run again by a restart this afternoon; restart the job itself.
- Register the hosted service after `UseActa`. Hosted services start in the order they were registered, and the one `UseActa` registers checks the database first, and creates its tables where `MigrateOnStartup` is set.
- A `jobs` command, such as `jobs migrate`, exits before a hosted service registered after `UseActa` starts, so it enqueues nothing.
- Run this program a second time on the same day and both of its starts answer `Deduplicated`: the day's job is already there.
- The job takes no input, so the enqueue names it by the call the manifest generates: `StartWorkAtStartupJobs.ImportCatalogue()`.
- The name in `[Job("import-catalogue")]` and the namespace in `[assembly: JobNamespace("start-work-at-startup")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

## Check yourself

1. Ten instances of an app start within the same second, each enqueuing the import under the same `PerDay` key. How many import jobs are there?
   - a) Ten: one for each instance
   - b) One: every instance after the first gets the first one's job back
   - c) None: the instances refuse each other
   - Answer: b. The key, not the caller, decides which job an enqueue names.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/000-fundamentals/031-start-work-at-startup/start-work-at-startup.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to save a record and start its job in one transaction](/learn/029-enqueue-in-transaction.md)
