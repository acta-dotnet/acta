// How to start a job from an HTTP endpoint and poll it
// A POST stores the job and answers 202 with its ref; a GET reads the status and, once the job has finished, the
// result.
using System.Net.Http.Json;
using Acta;
using Acta.Learn.AspNetEnqueueApi;

[assembly: JobNamespace("aspnet-enqueue-api")]

var builder = WebApplication.CreateBuilder(args);

builder.Services.UseActa(j =>
{
    j.UseLocalDatabase(builder.Configuration);
    j.AddWorker<AspnetEnqueueApiJobs>();
});

var app = builder.Build();

// learn: 1. Enqueue in the POST and answer 202 with the job's ref
// The job is a durable row before the response leaves, and the worker runs it after the request has ended. The
// ref goes into the address the client polls. A client that repeats the POST starts a second import; an idempotency
// key is what stops that.
app.MapPost("/imports", async (ImportCsv import, IJobs jobs) =>
{
    var job = await jobs.EnqueueAsync(import);
    return Results.Accepted($"/imports/{job.JobRef}", new { job.JobRef });
});

// learn: end

// learn: 2. Read the status, and the result once the job has finished
// `JobRef` binds from the route, so text that is no job ref answers 400 before this code runs. `GetAsync` answers
// null for a ref that names no job. A result exists only once the job has succeeded, so it is read then, and neither
// read waits.
app.MapGet("/imports/{jobRef}", async (JobRef jobRef, IJobs jobs) =>
{
    if (await jobs.GetAsync(jobRef) is not { } job)
    {
        return Results.NotFound();
    }

    var result = job.Status == JobStatusCode.Succeeded ? (await jobs.TryGetResultAsync<ImportResult>(jobRef)).Value : null;
    return Results.Ok(new ImportStatus(job.Status.ToString(), result));
});

// learn: end

await app.StartAsync();

// The program calls its own two endpoints once, as a client would: one POST, then the GET until the result is there.
using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
var accepted = await client.PostAsJsonAsync("/imports", new ImportCsv("acme", "customers.csv"));
Console.WriteLine($"POST /imports answered {(int)accepted.StatusCode}");

ImportStatus? status = null;
for (var poll = 0; poll < 150 && status?.Result is null; poll++)
{
    await Task.Delay(200);
    status = await client.GetFromJsonAsync<ImportStatus>(accepted.Headers.Location);
}

Console.WriteLine($"GET /imports/(the job's ref) answered {status!.Status}: {status.Result?.RowsImported} rows imported");
Console.WriteLine($"Listening on {app.Urls.First()}. POST /imports with {{ \"tenant\": \"acme\", \"fileName\": \"customers.csv\" }}.");

await app.WaitForShutdownAsync();

namespace Acta.Learn.AspNetEnqueueApi
{
    public sealed record ImportCsv(string Tenant, string FileName);

    public sealed record ImportResult(int RowsImported);

    public sealed record ImportStatus(string Status, ImportResult? Result);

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
}
