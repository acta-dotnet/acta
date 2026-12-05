// How to reach two Acta databases through one API
// Each host runs on a database of its own with a short permanent name: Acta calls a named database a ledger. `eu`
// reaches `us` by its HTTP API, so a caller talks to `eu` alone and names, in the `X-Acta-Ledger` header, the database
// each request is for.
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Acta;
using Acta.Dashboard;
using Acta.Learn.TwoDatabasesOneApi;
using Acta.Sqlite;

[assembly: JobNamespace("two-databases-one-api")]

// In production each host is an application of its own, beside its own database. One process here so the how-to runs
// without a second terminal.

// learn: 2. Reach the other database by its API
// `us` starts first, because `eu` needs its address. The `AddLedger` line gives `eu` the API of the database named `us`;
// `eu` never opens that database. `StartAsync` is this program's helper that builds and starts one app on its own
// database.
var us = await StartAsync("us");
var eu = await StartAsync("eu", j => j.AddLedger("us", l => l.UseApi($"{us.Urls.First()}/acta/api")));

// learn: end

using var api = new HttpClient { BaseAddress = new Uri($"{eu.Urls.First()}/acta/api/") };

// learn: 3. List the databases the host answers for
// `GET /v1/ledgers` takes no header. It lists the host's own database first, then its `AddLedger` lines.
var ledgers = await api.GetFromJsonAsync<JsonObject>("v1/ledgers");

// learn: end
Console.WriteLine($"eu lists the ledgers: {string.Join(", ", ledgers!["items"]!.AsArray().Select(l => l!["ledgerName"]))}");

foreach (var ledger in new[] { "us", "eu" })
{
    // learn: 5. Enqueue on either database through eu
    // The body names the job, which takes no input. `eu` answers for its own database. It sends a request for `us` on
    // to `us`'s API after its own checks, and answers with `us`'s answer, marked `X-Acta-Ledger: us`.
    using var enqueued = await SendAsync(
        HttpMethod.Post,
        "v1/jobs",
        ledger,
        new { jobNamespace = "two-databases-one-api", jobName = "say-hello" }
    );
    var mark = enqueued.Headers.TryGetValues("X-Acta-Ledger", out var marks) ? marks.Single() : "none";

    // learn: end
    var jobRef = (await enqueued.Content.ReadFromJsonAsync<JsonObject>())!["jobRef"];

    // A read names its database the same way: the job is read through eu until it has run.
    while (true)
    {
        using var read = await SendAsync(HttpMethod.Get, $"v1/jobs/{jobRef}", ledger);
        if ((string?)(await read.Content.ReadFromJsonAsync<JsonObject>())!["status"] == "succeeded")
        {
            break;
        }
        await Task.Delay(100);
    }

    Console.WriteLine($"POST /v1/jobs for {ledger} -> {(int)enqueued.StatusCode}, the answer's X-Acta-Ledger: {mark}");
}

using var unnamed = await SendAsync(HttpMethod.Get, "v1/jobs", ledger: null);
var problem = await unnamed.Content.ReadFromJsonAsync<JsonObject>();
Console.WriteLine($"GET /v1/jobs for no ledger -> {(int)unnamed.StatusCode} {problem!["reasonCode"]}");

await eu.StopAsync();
await us.StopAsync();

// One call to eu, for the database `ledger` names, or for none.
async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? ledger, object? body = null)
{
    // A request that writes must be confirmed, and a JSON body's content type does that.
    using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };

    // learn: 4. Name the database in a header
    // `X-Acta-Ledger` names the database a request is for. A host whose database has a name answers only a request that
    // names one, and answers 400 with the reason `ledger-required` without it.
    if (ledger is not null)
    {
        request.Headers.Add("X-Acta-Ledger", ledger);
    }

    // learn: end
    return await api.SendAsync(request);
}

// One host: its own SQLite file, a worker, and the dashboard with its API under /acta.
async Task<WebApplication> StartAsync(string ledger, Action<IActaBuilder>? configure = null)
{
    var builder = WebApplication.CreateBuilder(args);

    // Suppress framework noise so the program's output stays readable.
    builder.Logging.SetMinimumLevel(LogLevel.Warning);

    builder.Services.UseActa(j =>
    {
        // learn: 1. Give each host its own database, and name it
        // `LedgerName` names the database at the host's first start, which logs a warning that says so. The name is
        // permanent: every ref the database hands out carries it, and a host configured with another name is refused.
        // Each SQLite file is named for its database, so the next run opens it under the same name.
        j.UseSqlite($"Data Source={Path.Combine(Path.GetTempPath(), $"acta-two-databases-one-api-{ledger}.db")}", o =>
        {
            o.LedgerName = ledger;
            o.MigrateOnStartup = true;
        });

        // learn: end
        j.AddWorker<TwoDatabasesOneApiJobs>();
        configure?.Invoke(j);
    });

    var app = builder.Build();

    // Port 0: the operating system picks a free port, which `app.Urls` answers once the host has started.
    app.Urls.Add("http://127.0.0.1:0");

    // EnableControls turns on the routes that write, the enqueue among them.
    app.MapActa("/acta", o => o.EnableControls = true);
    await app.StartAsync();
    return app;
}

namespace Acta.Learn.TwoDatabasesOneApi
{
    public static class SayHelloJob
    {
        [Job("say-hello")]
        public static Task Handle(JobContext ctx)
        {
            // A ref on a named database carries the name, as in job_...@us: this prints the database whose worker ran it.
            Console.WriteLine($"say-hello ran on {ctx.JobRef.Ledger}");
            return Task.CompletedTask;
        }
    }
}
