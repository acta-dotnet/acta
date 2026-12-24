// How to run a dashboard with no database of its own
// A host with no database of its own serves the dashboard and the HTTP API over databases other applications own: its
// `AddActa` holds an `AddLedger` line with `UseApi` for each, and no provider. Acta calls such a host a hub. It runs no
// worker and deploys nothing, and every request names the database it is about.
using System.Text.Json.Nodes;
using Acta;
using Acta.AspNetCore;
using Acta.Dashboard;
using Acta.Learn.DashboardWithoutDatabase;
using Acta.Sqlite;

[assembly: JobNamespace("notifications")]

// The applications that own the databases, billing and shipping. In production each is a service of its own; here they
// run in this process, so the how-to needs no second terminal.
var billing = await StartApplicationAsync("billing");
var shipping = await StartApplicationAsync("shipping");

// Billing's own code enqueues a notification, and billing's worker sends it.
var notification = await billing.Services.GetRequiredService<IJobs>().EnqueueAsync(new NotifyCustomer("INV-1001"));
(await notification.WaitAsync()).ThrowIfFailed();

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.Logging.SetMinimumLevel(LogLevel.Warning);

// learn: 2. Register each database by its API, and no provider
// Each `AddLedger` line names a database and the address of its HTTP API, and each further database is one more line.
// Here each address carries the port the operating system picked for the application; in production it is the
// service's own address, such as `https://billing.internal/acta/api`. With no `UseSqlite`, `UsePostgres` or
// `UseSqlServer` the host has no database of its own: it connects to none when it starts, and runs no worker, migration
// or deploy.
builder.Services.AddActa(j =>
{
    j.AddLedger("billing", l => l.UseApi($"{billing.Urls.First()}/acta/api"));
    j.AddLedger("shipping", l => l.UseApi($"{shipping.Urls.First()}/acta/api"));
});

// learn: end

var hub = builder.Build();

// learn: 3. Serve the dashboard over all of them
// `MapActa` serves the dashboard and the HTTP API over every database the lines name. The browser talks to this host
// alone, and the host sends each request on to the database it names.
hub.MapActa("/acta");

// learn: end

await hub.StartAsync();

using var http = new HttpClient { BaseAddress = new Uri($"{hub.Urls.First()}/acta/api/v1/") };

var ledgers = await http.GetFromJsonAsync<JsonNode>("ledgers");
Console.WriteLine($"GET /v1/ledgers -> {string.Join(", ", ledgers!["items"]!.AsArray().Select(ledger => ledger!["ledgerName"]))}");

// learn: 4. Name the database in each request
// The `X-Acta-Ledger` header says which database a request is about. The hub sends the request on to that database's
// API and answers with its answer, marked with the same header.
using var request = new HttpRequestMessage(HttpMethod.Get, $"jobs/{notification.JobRef}");
request.Headers.Add("X-Acta-Ledger", "billing");
using var response = await http.SendAsync(request);

// learn: end
var job = await response.Content.ReadFromJsonAsync<JsonNode>();
var answeredBy = response.Headers.GetValues("X-Acta-Ledger").Single();
Console.WriteLine(
    $"GET /v1/jobs/{notification.JobRef} with X-Acta-Ledger: billing -> {(int)response.StatusCode} {job!["status"]}, from {answeredBy}"
);

// Every route but the ledger list and the host's capabilities needs the header.
using var unnamed = await http.GetAsync("jobs");
var refusal = await unnamed.Content.ReadFromJsonAsync<JsonNode>();
Console.WriteLine($"GET /v1/jobs with no X-Acta-Ledger -> {(int)unnamed.StatusCode} {refusal!["reasonCode"]}");

Console.WriteLine($"Dashboard: {hub.Urls.First()}/acta");
Console.WriteLine("Press Ctrl+C to stop.");

await hub.WaitForShutdownAsync();
await shipping.StopAsync();
await billing.StopAsync();

// An application that owns its database: a SQLite file of its own under the temp folder, its worker, and Acta's HTTP
// API on a port the operating system picks. The hub serves the dashboard, so the application maps the API alone.
async Task<WebApplication> StartApplicationAsync(string name)
{
    var appBuilder = WebApplication.CreateBuilder(args);
    appBuilder.WebHost.UseUrls("http://127.0.0.1:0");
    appBuilder.Logging.SetMinimumLevel(LogLevel.Warning);
    appBuilder.Services.AddActa(j =>
    {
        // learn: 1. Give each application's database a name
        // The hub asks for a database by its name. Acta calls a named database a ledger, and `LedgerName` gives the name.
        // The first start writes it into the database, and the name is permanent.
        j.UseSqlite($"Data Source={Path.Combine(Path.GetTempPath(), $"acta-dashboard-without-database-{name}.db")}", sqlite =>
        {
            sqlite.LedgerName = name;
            sqlite.MigrateOnStartup = true; // applies the schema at start; with a deploy step, run "jobs migrate" there instead
        });
        // learn: end
        j.AddWorker<NotificationsJobs>();
    });

    var app = appBuilder.Build();
    app.MapActaApi("/acta/api");
    await app.StartAsync();
    return app;
}

namespace Acta.Learn.DashboardWithoutDatabase
{
    public sealed record NotifyCustomer(string NotificationId);

    public static class NotifyCustomerJob
    {
        [Job("notify-customer")]
        public static void Handle(NotifyCustomer input) => Console.WriteLine($"[worker] notified the customer of {input.NotificationId}");
    }
}
