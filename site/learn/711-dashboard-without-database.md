# How to run a dashboard with no database of its own

A host with no database of its own serves the dashboard and the HTTP API over databases other applications own: its `AddActa` holds an `AddLedger` line with `UseApi` for each, and no provider. Acta calls such a host a hub. It runs no worker and deploys nothing, and every request names the database it is about.

## 1. Give each application's database a name

The hub asks for a database by its name. Acta calls a named database a ledger, and `LedgerName` gives the name. The first start writes it into the database, and the name is permanent.

The lines that matter:

```csharp
j.UseSqlite($"Data Source={Path.Combine(Path.GetTempPath(), $"acta-dashboard-without-database-{name}.db")}", sqlite =>
{
    sqlite.LedgerName = name;
    sqlite.MigrateOnStartup = true; // local development only; in production a deploy step runs "jobs migrate"
});
```

In `dashboard-without-database.cs` (excerpt):

```csharp
j.UseSqlite($"Data Source={Path.Combine(Path.GetTempPath(), $"acta-dashboard-without-database-{name}.db")}", sqlite =>
{
    sqlite.LedgerName = name;
    sqlite.MigrateOnStartup = true; // local development only; in production a deploy step runs "jobs migrate"
});
j.AddWorker<NotificationsJobs>();
```

## 2. Register each database by its API, and no provider

Each `AddLedger` line names a database and the address of its HTTP API, and each further database is one more line. Here each address carries the port the operating system picked for the application; in production it is the service's own address, such as `https://billing.internal/acta/api`. With no `UseSqlite`, `UsePostgres` or `UseSqlServer` the host has no database of its own: it connects to none when it starts, and runs no worker, migration or deploy.

The lines that matter:

```csharp
builder.Services.AddActa(j =>
{
    j.AddLedger("billing", l => l.UseApi($"{billing.Urls.First()}/acta/api"));
    j.AddLedger("shipping", l => l.UseApi($"{shipping.Urls.First()}/acta/api"));
});
```

In `dashboard-without-database.cs` (excerpt):

```csharp
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.Logging.SetMinimumLevel(LogLevel.Warning);

builder.Services.AddActa(j =>
{
    j.AddLedger("billing", l => l.UseApi($"{billing.Urls.First()}/acta/api"));
    j.AddLedger("shipping", l => l.UseApi($"{shipping.Urls.First()}/acta/api"));
});

var hub = builder.Build();

hub.MapActa("/acta");

await hub.StartAsync();
```

## 3. Serve the dashboard over all of them

`MapActa` serves the dashboard and the HTTP API over every database the lines name. The browser talks to this host alone, and the host sends each request on to the database it names.

The lines that matter:

```csharp
hub.MapActa("/acta");
```

In `dashboard-without-database.cs` (excerpt):

```csharp
var hub = builder.Build();

hub.MapActa("/acta");

await hub.StartAsync();

using var http = new HttpClient { BaseAddress = new Uri($"{hub.Urls.First()}/acta/api/v1/") };
```

## 4. Name the database in each request

The `X-Acta-Ledger` header says which database a request is about. The hub sends the request on to that database's API and answers with its answer, marked with the same header.

The lines that matter:

```csharp
using var request = new HttpRequestMessage(HttpMethod.Get, $"jobs/{notification.JobRef}");
request.Headers.Add("X-Acta-Ledger", "billing");
using var response = await http.SendAsync(request);
```

In `dashboard-without-database.cs` (excerpt):

```csharp
using var http = new HttpClient { BaseAddress = new Uri($"{hub.Urls.First()}/acta/api/v1/") };

var ledgers = await http.GetFromJsonAsync<JsonNode>("ledgers");
Console.WriteLine($"GET /v1/ledgers -> {string.Join(", ", ledgers!["items"]!.AsArray().Select(ledger => ledger!["ledgerName"]))}");

using var request = new HttpRequestMessage(HttpMethod.Get, $"jobs/{notification.JobRef}");
request.Headers.Add("X-Acta-Ledger", "billing");
using var response = await http.SendAsync(request);
var job = await response.Content.ReadFromJsonAsync<JsonNode>();
var answeredBy = response.Headers.GetValues("X-Acta-Ledger").Single();
Console.WriteLine(
    $"GET /v1/jobs/{notification.JobRef} with X-Acta-Ledger: billing -> {(int)response.StatusCode} {job!["status"]}, from {answeredBy}"
);
```

## 5. The job it acts on

`dashboard-without-database.cs` (excerpt):

```csharp
public static class NotifyCustomerJob
{
    [Job("notify-customer")]
    public static void Handle(NotifyCustomer input) => Console.WriteLine($"[worker] notified the customer of {input.NotificationId}");
}
```

## 6. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/700-topology-and-deployment/711-dashboard-without-database
```

Its output must contain:

```text
[worker] notified the customer of INV-1001
GET /v1/ledgers -> billing, shipping
with X-Acta-Ledger: billing -> 200 succeeded, from billing
GET /v1/jobs with no X-Acta-Ledger -> 400 ledger-required
Dashboard: http://127.0.0.1:
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- A host whose `AddActa` selects no provider, and whose `AddLedger` lines each give `UseApi` alone, is a hub: with `MapActa` it serves the dashboard and the HTTP API over the databases its lines name, and holds none of its own. A line with a provider, or an `AddWorker`, stops it at startup with a message that names the fix. It runs no worker, migration or deploy, and a `jobs` verb on it prints one line and exits 1.
- Every database a hub reaches is a ledger, Acta's word for a named database: its own application sets the name in `LedgerName`, and the hub's `AddLedger` line carries the same name. A ledger keeps the first name it is given, and a rename is not supported.
- The hub connects to no database when it starts. The browser talks to the hub alone, so a database's API needs no CORS setting and no address the browser can reach. `GET /v1/ledgers` lists the hub's lines and takes no header. Every other route but `GET /v1/capabilities` needs `X-Acta-Ledger` with the name of a database, and answers `400` with `ledger-required` without it.
- A database that does not answer is `502` with `ledger-unreachable` for the requests that name it, and the others answer as before. The dashboard reads it `Unreachable` on its own row.
- The hub first makes every check it makes for a request (the permission, controls enabled, the confirmation), then sends the request on with the caller's `Authorization` header, and that database's API checks it again. A control shows only where the hub and the database both enable controls.
- Here every host answers this machine only, as `LocalOnly` does by default, and nobody signs in. In production the hub and each database's API set `LocalOnly = false` with `RequirePermissions`, and each accepts the caller's token. A database the hub reaches over loopback sees each request as a local one, so with no authorization of its own it rests on the hub's check alone: give it `RequirePermissions` as well. [Put the dashboard behind your sign-in](/learn/414-dashboard-sign-in.md) shows the sign-in on one host.
- The name in `[Job("notify-customer")]` and the namespace in `[assembly: JobNamespace("notifications")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `NotifyCustomer` is stored with each job as its input. Add a field as optional or with a default. A renamed, removed or retyped field needs a new job name such as `notify-customer-v2`, and the old handler stays registered until its jobs have finished: [Change a job's input without breaking the jobs already stored](/learn/502-job-versions.md).

## Check yourself

1. Operators sign in at the hub, and the hub checks their permissions. Does each database's API behind it need authorization of its own?
   - a) No, the hub's check covers the databases behind it
   - b) Yes, each database's API checks the request again and needs `RequirePermissions` too
   - c) Only when the database runs on another machine than the hub
   - Answer: b. The hub sends the request on with the caller's `Authorization` header, and both ends check it. A database the hub reaches over loopback sees each request as a local one, so with no authorization of its own it rests on the hub's check alone. On another machine its API has to set `LocalOnly = false`, and then its startup throws without authorization unless `Advanced.UnsafeAllowAnonymousRemoteAccess` is set.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/700-topology-and-deployment/711-dashboard-without-database/dashboard-without-database.cs)

Verified with every Acta release

## Next

- [How to change a job's input without breaking the jobs already stored](/learn/502-job-versions.md)
