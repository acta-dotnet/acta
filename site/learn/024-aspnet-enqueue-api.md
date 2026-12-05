# How to start a job from an HTTP endpoint and poll it

A POST stores the job and answers 202 with its ref; a GET reads the status and, once the job has finished, the result.

## 1. Enqueue in the POST and answer 202 with the job's ref

The job is a durable row before the response leaves, and the worker runs it after the request has ended. The ref goes into the address the client polls. A client that repeats the POST starts a second import; an idempotency key is what stops that.

The lines that matter:

```csharp
app.MapPost("/imports", async (ImportCsv import, IJobs jobs) =>
{
    var job = await jobs.EnqueueAsync(import);
    return Results.Accepted($"/imports/{job.JobRef}", new { job.JobRef });
});
```

In `Program.cs` (excerpt):

```csharp
var app = builder.Build();

app.MapPost("/imports", async (ImportCsv import, IJobs jobs) =>
{
    var job = await jobs.EnqueueAsync(import);
    return Results.Accepted($"/imports/{job.JobRef}", new { job.JobRef });
});
```

## 2. Read the status, and the result once the job has finished

`JobRef` binds from the route, so text that is no job ref answers 400 before this code runs. `GetAsync` answers null for a ref that names no job. A result exists only once the job has succeeded, so it is read then, and neither read waits.

The lines that matter:

```csharp
app.MapGet("/imports/{jobRef}", async (JobRef jobRef, IJobs jobs) =>
{
    if (await jobs.GetAsync(jobRef) is not { } job)
    {
        return Results.NotFound();
    }

    var result = job.Status == JobStatusCode.Succeeded ? (await jobs.TryGetResultAsync<ImportResult>(jobRef)).Value : null;
    return Results.Ok(new ImportStatus(job.Status.ToString(), result));
});
```

In `Program.cs` (excerpt):

```csharp
app.MapPost("/imports", async (ImportCsv import, IJobs jobs) =>
{
    var job = await jobs.EnqueueAsync(import);
    return Results.Accepted($"/imports/{job.JobRef}", new { job.JobRef });
});

app.MapGet("/imports/{jobRef}", async (JobRef jobRef, IJobs jobs) =>
{
    if (await jobs.GetAsync(jobRef) is not { } job)
    {
        return Results.NotFound();
    }

    var result = job.Status == JobStatusCode.Succeeded ? (await jobs.TryGetResultAsync<ImportResult>(jobRef)).Value : null;
    return Results.Ok(new ImportStatus(job.Status.ToString(), result));
});

await app.StartAsync();
```

## 3. The job it acts on

`Program.cs` (excerpt):

```csharp
public static class ImportCsvJob
{
    [Job("import-csv")]
    public static async Task<ImportResult> Handle(ImportCsv import, CancellationToken ct)
    {
        Console.WriteLine($"[{import.Tenant}] importing {import.FileName}");
        await Task.Delay(750, ct);
        return new ImportResult(RowsImported: 42);
    }
}
```

## 4. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/000-fundamentals/024-aspnet-enqueue-api
```

Its output must contain:

```text
POST /imports answered 202
answered Succeeded: 42 rows imported
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The POST answers as soon as the job is stored, and the work happens after the response. A request that waits for the work instead is a wait with a time limit: [Read the outcome of a wait that can time out](/learn/311-call-outcome-timeout.md).
- A client that repeats the POST, after a timeout of its own, starts a second job. Give the enqueue a key made from the request: [Keep a repeated request from creating a second job](/learn/010-idempotency-key.md).
- The ref in the address is the job's public identity. `JobRef` binds from the route, so a malformed ref answers 400 and a ref that names no job answers 404.
- To find the jobs of one request or one customer later, add a correlation key or tags to the enqueue: [Carry a correlation key from parent to child](/learn/408-correlation-id.md), [Label jobs so you can find them](/learn/018-tags.md).
- The name in `[Job("import-csv")]` and the namespace in `[assembly: JobNamespace("aspnet-enqueue-api")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `ImportCsv` is stored with each job as its input, and `ImportResult` as its result. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `import-csv-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/000-fundamentals/024-aspnet-enqueue-api/Program.cs)

Verified with every Acta release

`UseLocalDatabase` is a helper of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.

## Next

- [How to build a small shipping app, end to end](/learn/026-first-job.md)
