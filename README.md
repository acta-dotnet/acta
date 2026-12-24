<div align="center">

<img src="./site/assets/readme-mark.svg" alt="The Acta mark: a swarm of points turns around its upright axis and settles into the letter A" width="310">

# Acta

**One runtime for jobs & workflows.**

Start with a background job.
Grow into durable workflows.
Keep your database.

[![CI](https://github.com/acta-dotnet/acta/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/acta-dotnet/acta/actions/workflows/ci.yml) [![NuGet](https://img.shields.io/nuget/v/Acta.svg?label=nuget)](https://www.nuget.org/packages/Acta) [![License](https://img.shields.io/badge/license-Apache--2.0-blue.svg)](./LICENSE) [![Website](https://img.shields.io/badge/website-useacta.net-2fd6a8.svg)](https://useacta.net/)

[Get started](https://useacta.net/start) | [Learn](https://useacta.net/learn) | [Features](https://useacta.net/features) | [Documentation](./docs/README.md) | [For AI assistants](https://useacta.net/llms.txt)

</div>

---

Acta runs jobs and workflows inside your .NET app, as plain C# methods.
Every job, step, wait, and schedule is a row in the PostgreSQL, SQL Server, or SQLite database you already have, so you can ask SQL what happened.
There is no broker, sidecar, or separate server to run.
It is free under Apache-2.0: no paid edition, no feature limits.

> **Stable since 1.0.0.** The data model is frozen: the schema and the persisted codes change only by additive migrations, so every upgrade is a migration on the database you have.
> Storage a release candidate provisioned is drained and provisioned again first: the [release notes](./docs/release-notes.md#100) give the steps, which drop only what Acta created.
> Bring a real workload; the evidence behind each tag is in the repository.

## A workflow is one C# method

```csharp
[Job("fulfill-order")]
public async Task Fulfill(Order order, JobContext ctx, CancellationToken ct)
{
    await ctx.RunStepAsync("reserve-stock",
        step => inventory.ReserveAsync(order.Id, step.IdempotencyKey, ct));

    var charge = await ctx.RunStepAsync("charge-card",
        step => payments.ChargeAsync(order.Id, step.IdempotencyKey, ct));

    await ctx.RunStepAsync("send-receipt",
        step => mail.SendReceiptAsync(order.Id, charge.Id, step.IdempotencyKey, ct));
}
```

Kill the worker right after `charge-card`.
Another one runs the method again from the top, the finished steps return their saved results, and only the receipt is left to send.

A finished step never runs again.
A step that was interrupted before Acta recorded it does, as in every durable execution engine.
That is what `step.IdempotencyKey` is for: the retry sends the key the first try sent, so a payment API that honors it charges once.
Put each outside effect in a step of its own, because a line outside a step runs every time the method does.

## Start here

Read [What you can do with Acta](https://useacta.net/articles/what-you-can-do-with-acta) first, then build something.
Working with an AI assistant?
Give it [useacta.net/llms.txt](https://useacta.net/llms.txt), which says when Acta fits a project and how to add it correctly.

<table>
<tr>
<td width="25%" valign="top"><a href="https://useacta.net/articles/what-you-can-do-with-acta"><img src="./site/assets/pictures/what-you-can-do-with-acta.svg" alt="A gift with a C# tag" height="96"><br><b>What you can do with Acta</b></a><br>From a welcome email to a workflow that survives a crash.</td>
<td width="25%" valign="top"><a href="https://useacta.net/learn/first-project"><img src="./site/assets/pictures/first-project.svg" alt="A report" height="96"><br><b>Build a report service</b></a><br>Your first project, from an empty folder to a report that survives a crash.</td>
<td width="25%" valign="top"><a href="https://useacta.net/learn/triple-double"><img src="./site/assets/pictures/triple-double.svg" alt="A basketball and a hoop" height="96"><br><b>Survive a triple-double</b></a><br>Kill a worker in the middle of a job and watch another one finish it.</td>
<td width="25%" valign="top"><a href="https://useacta.net/learn/ai-agent"><img src="./site/assets/pictures/ai-agent.svg" alt="An AI agent" height="96"><br><b>Build an AI agent</b></a><br>It survives a crash and asks a person before it refunds.</td>
</tr>
</table>

## Run your first job

From an empty folder, with the [.NET 10](https://dotnet.microsoft.com/download/dotnet/10.0) or [.NET 11](https://dotnet.microsoft.com/download/dotnet/11.0) SDK and nothing else.
It runs on embedded SQLite.

```bash
dotnet new web -n Shipping && cd Shipping
dotnet add package Acta.Sqlite
dotnet add package Acta.Dashboard
```

Replace `Program.cs` with this, all of it:

```csharp
using Shipping;                 // the generated manifest lands in your project's root namespace
using Acta;
using Acta.Dashboard;
using Acta.Sqlite;

[assembly: JobNamespace("shipping")]   // the namespace every job of this project is stored under

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddActa(j =>
{
    j.UseSqlite(sqlite =>
    {
        sqlite.ConnectionString = "Data Source=acta-local.db";
        sqlite.MigrateOnStartup = true;   // applies the schema at start; with a deploy step, run "jobs migrate" there instead
    });
    j.AddWorker<ShippingJobs>();
    j.AddCli();   // lets you ask the app about a job: dotnet run -- jobs explain <job-ref>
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

The endpoint answers `202 Accepted` with the job's ref once the row is stored, and a worker in the same process runs it.
`ShippingJobs` is the manifest: at build time Acta's source generator writes it from every `[Job]` handler in the project, into the project's root namespace, and names it after the namespace `[assembly: JobNamespace("shipping")]` declares.
`AddWorker<ShippingJobs>()` runs them all.
Swap the package and the `using` for `Acta.Postgres` or `Acta.SqlServer` and `UseSqlite` for `UsePostgres` or `UseSqlServer`, point the connection string at your server, and nothing else changes.

## Where's my job?

Open `acta-local.db` in whatever you use for SQL and ask:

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

There's your order.
It went through on the first try.
The other two are Acta's own jobs: one clears out old rows, the other sends alerts.

Now stop the app, start it again, and run the query once more.
Nothing is gone.
To see everything that happened to a job along the way, look in `acta_events_view`.

If you'd rather click, the dashboard at `/acta` shows the same rows.
Refs look a little different there: `job_01a1b2dcc57a7f0e9e94d65c1a009f58` is the first one above ([why](./docs/developer-guide.md#three-identities)).

## What do you want to do?

Each line links to a how-to: a small program you can run on your own machine.
[The Learn page](https://useacta.net/learn) sorts all of them by topic and takes your question in plain words, and [this table](./docs/reference/how-tos.md) lists every one.

### Start a job

| You want to | In C# |
| --- | --- |
| [Start a job and go on](https://useacta.net/learn/001-hello-acta) | `await jobs.EnqueueAsync(new ShipOrder(1042));` |
| [Save a record and start its job in one transaction](https://useacta.net/learn/029-enqueue-in-transaction) | `await jobs.EnqueueAsync(transaction, new ShipOrder(1042));` |
| [Do the same in one EF Core save](https://useacta.net/learn/030-enqueue-with-ef-core) | `db.Enqueue(order, o => new ShipOrder(o.Id));` |
| [Run a job once, later](https://useacta.net/learn/011-delayed-job) | `await jobs.ScheduleAsync(new ShipOrder(1042), TimeSpan.FromHours(1));` |
| [Keep a repeated request from creating a second job](https://useacta.net/learn/010-idempotency-key) | `await jobs.EnqueueAsync(new ShipOrder(1042), o => o.IdempotencyKey("ship-order:1042"));` |
| [Run every day at a set hour in your time zone](https://useacta.net/learn/104-timezone-schedule) | `[Schedule("morning", "0 8 * * *", TimeZoneId = "Europe/Berlin")]` |
| [Keep a schedule inside office hours](https://useacta.net/learn/112-office-hours) | `[Schedule("quarter-hourly", "*/15 * * * *", Availability = "office-hours")]` |
| [Keep another system in sync](https://useacta.net/learn/109-continuous-synchronization) | `[Job("sync-orders", ScheduledDelivery = ScheduledDelivery.Permanent)]` |

### Grow it into a workflow

| You want to | In C# |
| --- | --- |
| [Keep finished work from repeating](https://useacta.net/learn/202-durable-step) | `await ctx.RunStepAsync("charge-card", step => ChargeAsync(step.IdempotencyKey));` |
| [Keep a value across retries](https://useacta.net/learn/203-durable-variable) | `var proofId = await ctx.GetOrSetVariableAsync("proof-id", Guid.NewGuid);` |
| [Wait for a person](https://useacta.net/learn/204-wait-signal) | `var answer = await ctx.WaitSignalAsync<Approval>("approval", TimeSpan.FromDays(14));` |
| [Wait for time to pass](https://useacta.net/learn/205-durable-sleep) | `await ctx.SleepAsync("trial-ends", TimeSpan.FromDays(3));` |
| [Fan out over a list and merge the results](https://useacta.net/learn/212-fan-out-join) | `var sent = await ctx.MapAsync("invoice", ids, itemKey: id => id, child: id => new SendInvoice(id));` |
| [Call another job and use its result](https://useacta.net/learn/213-call-child) | `var image = await ctx.CallChildAsync("thumbnail", new RenderThumbnail(42));` |
| [Refuse to repeat a side effect after a crash](https://useacta.net/learn/220-at-most-once-step) | `await ctx.RunStepAsync("wire-money", step => WireAsync(), atMostOnce: true);` |
| [Undo the work when the last attempt fails](https://useacta.net/learn/210-step-retry) | `catch (Exception ex) when (ctx.EndsJob(ex))` |

### Keep order and limits

| You want to | In C# |
| --- | --- |
| [Apply each customer's changes in order](https://useacta.net/learn/223-lane-per-customer) | `await jobs.EnqueueAsync(new ShipOrder(1042), o => o.Lane("customer-7"));` |
| [Limit how many jobs run at once](https://useacta.net/learn/209-concurrency-key) | `[Job("render-video", ConcurrencyLimit = 2)]` |
| [Stay under a partner's quota](https://useacta.net/learn/226-partner-api-quota) | `[Job("push-order", RateLimit = "4/s", RateName = "partner-api")]` |
| [Let one job at a time touch a resource](https://useacta.net/learn/207-run-with-lock) | `await ctx.RunWithLockAsync("inventory", () => UpdateAsync());` |
| [Limit how many times a job retries](https://useacta.net/learn/016-max-attempts) | `[Job("send-invoice", MaxAttempts = 5, Backoff = "5s..10m x2 ~20%")]` |

### Run it and look inside

| You want to | With |
| --- | --- |
| [See your jobs in the dashboard](https://useacta.net/learn/022-dashboard) | `app.MapActa("/acta");` |
| [Ask why a job is stuck](https://useacta.net/learn/021-jobs-cli) | `jobs explain` on the command line |
| [Recover the work of a killed worker](https://useacta.net/learn/705-worker-crash-recovery) | nothing: another worker takes it when the lease ends |
| [Start a job in another Acta database](https://useacta.net/learn/709-job-in-another-database) | `await jobs.For("ai").EnqueueAsync(AiJobs.Describe(new Describe("sku-1")));` |
| [Start a job from a transaction in another database](https://useacta.net/learn/708-external-outbox) | an outbox table beside your own tables |
| [Test a job that waits, without sleeping](https://useacta.net/learn/802-testing-durable-jobs) | `ActaTestHost`, the real runtime one tick at a time |

## Read more

- [Your first job, end to end](./docs/first-job.md): a typed result, a failure that is final and one that retries, cancel, a wait with a timeout, and the first test.
- [Developer guide](./docs/developer-guide.md): steps, signals, child jobs, schedules, lanes, limits, and testing.
- [Operator guide](./docs/operator-guide.md): deploying with `jobs migrate` and `jobs deploy`, the dashboard and the CLI, alerts, and what happens when something fails.
- [How Acta works](https://useacta.net/how-it-works), and what it looks like [inside one worker](https://useacta.net/engine) and [across a fleet](https://useacta.net/fleet), with pictures you can step through.
- [Choosing Acta](./docs/choosing-acta.md): when Acta fits, when the tool you have is the better choice, and how to move from another scheduler.
- [Benchmark](https://useacta.net/benchmark) and [known limitations](./docs/known-limitations.md): what was measured for this release, and what Acta does not do.
- [Compatibility and support](./docs/compatibility-and-support.md): the supported databases and packages.
  `Acta.Postgres` also runs on CockroachDB and YugabyteDB, where conformance and 3-node failover are checked locally; the release run and the published benchmark cover PostgreSQL, SQL Server, and SQLite.
- [HTTP contract](./docs/reference/openapi.json): `Acta.AspNetCore` serves a JSON API described by this OpenAPI document, and standard OpenAPI tools generate a client from it.
- [Every page, by the question it answers](./docs/README.md).

## How this was built

I have spent years building and running backend systems in production.
Acta is how I think durable execution should work; I did not copy another library's API.
Before anything went public, it went through three private repositories, where I worked out the relational data model, the native SQL for each database, and how execution behaves.

Yes, AI writes the code.
Every decision is mine: the architecture, the data model, the API, the UX and the releases.
Every non-trivial change starts with a plan, and I grill it until the edge cases hold.
Only then is code written.
An AI assistant implements it from a written brief, in small slices.
Then a model from a different family reviews it and tries to break it, because two models from the same family agree too easily.
The tools change.
The direction and the final call to ship stay mine.

Nothing ships on trust.
Every change has to pass hundreds of conformance specs against real PostgreSQL, SQL Server and SQLite databases.
Every release also has to pass [Acta Verify](./tools/Acta.Verify/README.md), which does to Acta what production does: it kills workers, freezes them, crashes the database and loses its answers, then checks every job against the outcome it had to have.
The longest crash test kills a worker every five seconds while a million jobs run.
One wrong job stops the release.
Speed is measured in the same run and published as it came out.

The checks are tested too.
I had Acta broken on purpose, one fault at a time, such as a timer that fires early or a lane that runs out of order, until the tests caught each one.
The verdicts are in the [release notes](./docs/release-notes.md), the numbers in the [benchmark](./docs/reference/benchmark.md).

## License

Apache-2.0.
The runtime, dashboard, CLI, and official SQL providers are free.
See [`LICENSE`](./LICENSE).
