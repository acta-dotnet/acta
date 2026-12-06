# Acta

**Workflows and jobs that survive restarts.** Everything is a job, and every job is a row.

Write workflows and jobs as plain C# handlers, and Acta keeps them as rows in the Postgres, SQL Server, or SQLite database you already run.

Made for developers who want to read every job in SQL, and for the [AI agents](https://useacta.net/llms.txt) that build with them.

[![CI](https://github.com/acta-dotnet/acta/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/acta-dotnet/acta/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/vpre/Acta.svg?label=nuget)](https://www.nuget.org/packages/Acta)
[![License](https://img.shields.io/badge/license-Apache--2.0-blue.svg)](./LICENSE)
[![Website](https://img.shields.io/badge/website-useacta.net-2fd6a8.svg)](https://useacta.net/)

> **1.0.0-rc.16.** A release candidate: the data model, the schema and the persisted codes, freezes at 1.0.0, and until then a new candidate may still change it. This one re-cuts the baseline, so a database an earlier candidate provisioned is dropped and reprovisioned, and a SQLite file is deleted. 1.0.0 may still ask for a fresh database once more ([release notes](./docs/release-notes.md)). Bring a real workload; the evidence behind each tag is in the repository.

Acta is for background work that has to survive a crash and be explained afterwards. Jobs, retries, schedules, durable steps, long waits, child jobs, and operator controls are rows in the PostgreSQL, SQL Server, or SQLite database your application already uses, with no broker, sidecar, or separate server to run. `Acta.Postgres` also runs on CockroachDB and YugabyteDB (conformance on one node and 3-node failover verified locally; release validation and the published benchmark stay on PostgreSQL, SQL Server, and SQLite; see [compatibility and support](./docs/compatibility-and-support.md)). A finished step is recorded and never runs again. Put each outside effect in a step of its own; a line outside a step runs on every entry. As in every durable execution engine, work that was not yet recorded can run again after a crash, so an outside effect takes an idempotency key or a step that checks first.

Acta is free and open source under Apache-2.0: no paid edition, no feature limits, no license fee. A coding agent builds from [useacta.net/llms.txt](https://useacta.net/llms.txt), which says when Acta fits a project and how to add it correctly.

## Run a job

From an empty folder, with the [.NET 10](https://dotnet.microsoft.com/download/dotnet/10.0) or [.NET 11](https://dotnet.microsoft.com/download/dotnet/11.0) SDK and nothing else. It runs on embedded SQLite.

```bash
dotnet new web -n Shipping && cd Shipping
dotnet add package Acta.Sqlite --prerelease
dotnet add package Acta.Dashboard --prerelease
```

Replace `Program.cs` with this, all of it:

```csharp
using Shipping;                 // the generated manifest lands in your project's root namespace
using Acta;
using Acta.Dashboard;
using Acta.Sqlite;

[assembly: JobNamespace("shipping")]   // the namespace every job of this project is stored under

var builder = WebApplication.CreateBuilder(args);

builder.Services.UseActa(j =>
{
    j.UseSqlite(sqlite =>
    {
        sqlite.ConnectionString = "Data Source=acta-local.db";
        sqlite.MigrateOnStartup = true;   // local development only; in production a deploy step runs "jobs migrate"
    });
    j.AddWorker<ShippingJobs>();
});

var app = builder.Build();
app.MapActa("/acta");           // dashboard + JSON API; local-only by default, controls disabled

// Your own endpoint enqueues: the job is a durable row before the response goes out.
app.MapPost("/orders/{orderId:int}", async (int orderId, IJobs jobs) =>
{
    var job = await jobs.EnqueueAsync(new ShipOrder(orderId));
    return Results.Accepted("/acta", new { job.JobRef });
});

app.Run();

public sealed record ShipOrder(int OrderId);

public static class ShippingHandlers
{
    [Job("ship-order")]
    public static void Handle(ShipOrder input) => Console.WriteLine($"Shipping order {input.OrderId}");
}
```

```bash
dotnet run
# then, in a second terminal, on the port dotnet run printed:
curl -X POST http://localhost:5090/orders/1042
# the app prints: Shipping order 1042
```

The endpoint answers `202 Accepted` with the job's ref once the row is stored, and a worker in the same process runs it. `ShippingJobs` is the manifest: at build time Acta's source generator writes it from every `[Job]` handler in the project, into the project's root namespace, and names it after the namespace `[assembly: JobNamespace("shipping")]` declares. `AddWorker<ShippingJobs>()` runs them all. Swap the package and the `using` for `Acta.Postgres` or `Acta.SqlServer` and `UseSqlite` for `UsePostgres` or `UseSqlServer`, point the connection string at your server, and nothing else changes.

## The row it leaves

The job was a row in `acta-local.db` before the handler ran, and it is still one afterwards:

```sql
SELECT job_ref, definition_name, job_status, failure_count
FROM   acta_jobs_view
WHERE  namespace_name = 'shipping'
ORDER  BY created_at_utc DESC;
```

```text
job_ref                               definition_name  job_status  failure_count
01a1b2dc-c57a-7f0e-9e94-d65c1a009f58  ship-order       succeeded   0
01a1b2dc-c4c4-7c88-8c55-0683945415fc  sys.retention    idle        0
01a1b2dc-c4c3-7ba6-9225-fd934de999c0  sys.alerts       idle        0
```

In SQL a ref is the UUID itself; the API, the CLI, and the dashboard write the same value as `job_` and its 32 hex digits, followed by `@` and the database's ledger name when it has one ([refs](./docs/developer-guide.md#three-identities)). The other two rows are Acta's own retention and alert jobs, which run the same way yours do. Stop the app and start it again: the rows are there, and so is every event of each job in `events_view`.

The dashboard at `/acta` on the same port reads the same tables. Here it is on a larger system, mid-run:

![Acta operator dashboard: the Overview captured mid-run with 100,000 jobs draining through two workers, showing a health verdict, 93,523 jobs ready, 128 executing on 128 executors, no failed jobs, no alerts, the worker heartbeats, and the next schedules](./site/assets/dash-dark-overview.webp)

## Where to go next

- [Your first job, end to end](./docs/first-job.md): a typed result, a failure that is final and one that retries, cancel, a wait with a timeout, and the first test.
- [Choosing Acta](./docs/choosing-acta.md): when Acta fits, when the tool you have is the better choice, and how to move from another scheduler.
- [Developer guide](./docs/developer-guide.md): steps, signals, child jobs, schedules, lanes, limits, and testing.
- [Operator guide](./docs/operator-guide.md): deploying with `jobs migrate` and `jobs deploy`, the dashboard and the CLI, alerts, and what happens when something fails.
- [HTTP contract](./docs/reference/openapi.json): `Acta.AspNetCore` serves a JSON API described by this OpenAPI document, and standard OpenAPI tools generate a client from it.
- [Engineering Labs](./docs/engineering-labs.md): each behavior as a runnable project in [`learn/`](./learn/), with the rows that show it.
- [Known limitations](./docs/known-limitations.md) and [compatibility and support](./docs/compatibility-and-support.md): what Acta does not do, the supported databases and packages, and the evidence behind each release.
- [Every page, by the question it answers](./docs/README.md), and the site at [useacta.net](https://useacta.net/).

## How this was built

Acta grew out of years of building and running backend production systems. It is designed from first principles around how I think durable execution should work, rather than modeled on another library's API. Before anything was published, it went through three private repositories focused on the relational data model, native SQL per provider, and execution semantics.

All architecture, data-model, API, UX, and release decisions are mine. Every non-trivial change starts with a planning and grilling pass until the edge cases hold, before code is written. For implementation and review, I use multiple AI coding and review assistants across different model families: written briefs drive scoped implementation slices, and a separate model family challenges the result in adversarial review, because agreement within one model family is cheap. The tools change over time, while the direction and final ship call stay mine.

Every change has to clear the same gates: hundreds of conformance specs against real PostgreSQL, SQL Server, and SQLite databases. Every release has to clear two more: chaos runs that kill a worker every five seconds and then check every job against its expected outcome, and a recorded benchmark round. The verdicts are in the [release notes](./docs/release-notes.md) and the numbers in the [benchmark](./docs/reference/benchmark.md).

## License

Apache-2.0. The runtime, dashboard, CLI, and official SQL providers are free. See [`LICENSE`](./LICENSE).
