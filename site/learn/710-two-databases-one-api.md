# How to reach two Acta databases through one API

Each host runs on a database of its own with a short permanent name: Acta calls a named database a ledger. `eu` reaches `us` by its HTTP API, so a caller talks to `eu` alone and names, in the `X-Acta-Ledger` header, the database each request is for.

## 1. Give each host its own database, and name it

`LedgerName` names the database at the host's first start, which logs a warning that says so. The name is permanent: every ref the database hands out carries it, and a host configured with another name is refused. Each SQLite file is named for its database, so the next run opens it under the same name.

The lines that matter:

```csharp
j.UseSqlite($"Data Source={Path.Combine(Path.GetTempPath(), $"acta-two-databases-one-api-{ledger}.db")}", o =>
{
    o.LedgerName = ledger;
    o.MigrateOnStartup = true;
});
```

In `two-databases-one-api.cs` (excerpt):

```csharp
j.UseSqlite($"Data Source={Path.Combine(Path.GetTempPath(), $"acta-two-databases-one-api-{ledger}.db")}", o =>
{
    o.LedgerName = ledger;
    o.MigrateOnStartup = true;
});
j.AddWorker<TwoDatabasesOneApiJobs>();
configure?.Invoke(j);
```

## 2. Reach the other database by its API

`us` starts first, because `eu` needs its address. The `AddLedger` line gives `eu` the API of the database named `us`; `eu` never opens that database. `StartAsync` is this program's helper that builds and starts one app on its own database.

The lines that matter:

```csharp
var us = await StartAsync("us");
var eu = await StartAsync("eu", j => j.AddLedger("us", l => l.UseApi($"{us.Urls.First()}/acta/api")));
```

In `two-databases-one-api.cs` (excerpt):

```csharp
[assembly: JobNamespace("two-databases-one-api")]

// In production each host is an application of its own, beside its own database. One process here so the how-to runs
// without a second terminal.

var us = await StartAsync("us");
var eu = await StartAsync("eu", j => j.AddLedger("us", l => l.UseApi($"{us.Urls.First()}/acta/api")));

using var api = new HttpClient { BaseAddress = new Uri($"{eu.Urls.First()}/acta/api/") };

var ledgers = await api.GetFromJsonAsync<JsonObject>("v1/ledgers");
Console.WriteLine($"eu lists the ledgers: {string.Join(", ", ledgers!["items"]!.AsArray().Select(l => l!["ledgerName"]))}");
```

## 3. List the databases the host answers for

`GET /v1/ledgers` takes no header. It lists the host's own database first, then its `AddLedger` lines.

The lines that matter:

```csharp
var ledgers = await api.GetFromJsonAsync<JsonObject>("v1/ledgers");
```

In `two-databases-one-api.cs` (excerpt):

```csharp
var us = await StartAsync("us");
var eu = await StartAsync("eu", j => j.AddLedger("us", l => l.UseApi($"{us.Urls.First()}/acta/api")));

using var api = new HttpClient { BaseAddress = new Uri($"{eu.Urls.First()}/acta/api/") };

var ledgers = await api.GetFromJsonAsync<JsonObject>("v1/ledgers");
Console.WriteLine($"eu lists the ledgers: {string.Join(", ", ledgers!["items"]!.AsArray().Select(l => l!["ledgerName"]))}");
```

## 4. Name the database in a header

`X-Acta-Ledger` names the database a request is for. A host whose database has a name answers only a request that names one, and answers 400 with the reason `ledger-required` without it.

The lines that matter:

```csharp
if (ledger is not null)
{
    request.Headers.Add("X-Acta-Ledger", ledger);
}
```

In `two-databases-one-api.cs` (excerpt):

```csharp
// One call to eu, for the database `ledger` names, or for none.
async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? ledger, object? body = null)
{
    // A request that writes must be confirmed, and a JSON body's content type does that.
    using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };

    if (ledger is not null)
    {
        request.Headers.Add("X-Acta-Ledger", ledger);
    }
    return await api.SendAsync(request);
}
```

## 5. Enqueue on either database through eu

The body names the job, which takes no input. `eu` answers for its own database. It sends a request for `us` on to `us`'s API after its own checks, and answers with `us`'s answer, marked `X-Acta-Ledger: us`.

The lines that matter:

```csharp
using var enqueued = await SendAsync(
    HttpMethod.Post,
    "v1/jobs",
    ledger,
    new { jobNamespace = "two-databases-one-api", jobName = "say-hello" }
);
var mark = enqueued.Headers.TryGetValues("X-Acta-Ledger", out var marks) ? marks.Single() : "none";
```

In `two-databases-one-api.cs` (excerpt):

```csharp
using var enqueued = await SendAsync(
    HttpMethod.Post,
    "v1/jobs",
    ledger,
    new { jobNamespace = "two-databases-one-api", jobName = "say-hello" }
);
var mark = enqueued.Headers.TryGetValues("X-Acta-Ledger", out var marks) ? marks.Single() : "none";
var jobRef = (await enqueued.Content.ReadFromJsonAsync<JsonObject>())!["jobRef"];
```

## 6. The job it acts on

`two-databases-one-api.cs` (excerpt):

```csharp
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
```

## 7. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/700-topology-and-deployment/710-two-databases-one-api
```

Its output must contain:

```text
eu lists the ledgers: eu, us
say-hello ran on us
POST /v1/jobs for us -> 201, the answer's X-Acta-Ledger: us
say-hello ran on eu
POST /v1/jobs for eu -> 201, the answer's X-Acta-Ledger: none
GET /v1/jobs for no ledger -> 400 ledger-required
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- Acta calls a named database a ledger. `LedgerName` names the database at the host's first start, and the name is permanent: a ledger keeps the first name it is given, every ref it hands out carries it (`job_...@us`), and a host configured with another name is refused. Every ref Acta stores stays bare, so naming a ledger changes no row but its own.
- Naming a database makes its callers send the header: a host whose ledger has a name answers a request only when its `X-Acta-Ledger` header names a ledger, and answers 400 with `reasonCode` `ledger-required` without it. `GET /v1/ledgers` and `GET /v1/capabilities` need no header.
- For a ledger an `AddLedger` line reaches with `UseApi`, the host first makes every check it makes for its own ledger, then sends the request on to that ledger's API with the caller's `Authorization` header and answers with its answer, marked `X-Acta-Ledger` with the ledger's name. Any other name answers 400 with `ledger-mismatch`, and a ledger that does not answer 502 with `ledger-unreachable`.
- A host with a `UseApi` line sets its own `LedgerName`, and no line carries the host's own name: both are checked when the host starts, the one time it reads the lines. The HTTP API and the dashboard reach another ledger through a `UseApi` line alone; `jobs.For("us")` in C# takes only a line with a provider.
- With `RequirePermissions` both ends check the caller: the host a request arrives at, and then the ledger it is sent on to, each reading the same scopes from the caller's token through `AddActaScopePolicies()`. A ledger's name in the middle of a scope holds it on that ledger alone: `acta.us.read` is read on `us`.
- This program checks no caller. `us` sees each request `eu` sends on over loopback as a local one, so with no authorization of its own it rests on `eu`'s check alone: give it `RequirePermissions` as well. The program runs both hosts in one process, on `acta-two-databases-one-api-eu.db` and `acta-two-databases-one-api-us.db` in the temp folder; delete both to start over.
- The name in `[Job("say-hello")]` and the namespace in `[assembly: JobNamespace("two-databases-one-api")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

## Check yourself

1. A caller sends `GET /v1/jobs` to `eu` with no `X-Acta-Ledger` header. What does `eu` answer?
   - a) The jobs of `eu`, since the request came to `eu`
   - b) 400 with `reasonCode` `ledger-required`
   - c) The jobs of every ledger `eu` reaches
   - Answer: b. A host whose ledger has a name answers only a request that names a ledger, its own included, so every caller of a named database sends the header. `GET /v1/ledgers` and `GET /v1/capabilities` are the routes that need none.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/700-topology-and-deployment/710-two-databases-one-api/two-databases-one-api.cs)

Verified with every Acta release

## Next

- [How to run a dashboard with no database of its own](/learn/711-dashboard-without-database.md)
