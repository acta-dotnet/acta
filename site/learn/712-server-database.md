# How to run Acta on PostgreSQL or SQL Server

One line of `UseActa` says which database holds the jobs. The handler, the enqueue and the worker are the same lines on PostgreSQL, SQL Server and SQLite.

## 1. Pick the database in one line

Each call comes from its own package: `Acta.Postgres`, `Acta.SqlServer`, `Acta.Sqlite`. Install the one you run on; nothing else in the program changes with the database. The connection string is the one your application already has: on a server Acta keeps its tables beside yours, in a schema of their own, `acta` unless you name another. With nothing set the program runs on a SQLite file; start it with `--Database postgres` or `--Database sqlserver`, and `--ConnectionStrings:acta` followed by your connection string, to run it on a server.

The lines that matter:

```csharp
var database = (builder.Configuration["Database"] ?? "sqlite").ToLowerInvariant();
var acta = builder.Configuration.GetConnectionString("acta");
var file = Path.Combine(Path.GetTempPath(), "acta-server-database.db");

builder.Services.UseActa(j =>
{
    switch (database)
    {
        case "postgres":
            j.UsePostgres(acta!, db => db.MigrateOnStartup = true);
            break;
        case "sqlserver":
            j.UseSqlServer(acta!, db => db.MigrateOnStartup = true);
            break;
        case "sqlite":
            j.UseSqlite($"Data Source={file}", db => db.MigrateOnStartup = true);
            break;
        default:
            throw new ArgumentException($"Database is postgres, sqlserver or sqlite, not {database}.");
    }
    j.AddWorker<ServerDatabaseJobs>();
});
```

In `server-database.cs` (excerpt):

```csharp
[assembly: JobNamespace("server-database")]

var builder = Host.CreateApplicationBuilder(args);

var database = (builder.Configuration["Database"] ?? "sqlite").ToLowerInvariant();
var acta = builder.Configuration.GetConnectionString("acta");
var file = Path.Combine(Path.GetTempPath(), "acta-server-database.db");

builder.Services.UseActa(j =>
{
    switch (database)
    {
        case "postgres":
            j.UsePostgres(acta!, db => db.MigrateOnStartup = true);
            break;
        case "sqlserver":
            j.UseSqlServer(acta!, db => db.MigrateOnStartup = true);
            break;
        case "sqlite":
            j.UseSqlite($"Data Source={file}", db => db.MigrateOnStartup = true);
            break;
        default:
            throw new ArgumentException($"Database is postgres, sqlserver or sqlite, not {database}.");
    }
    j.AddWorker<ServerDatabaseJobs>();
});

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();
```

## 2. The job it acts on

`server-database.cs` (excerpt):

```csharp
public static class CountOrdersJob
{
    private static readonly string[] OrderDays = ["2026-11-28", "2026-12-01", "2026-12-03", "2026-12-04"];

    [Job("count-orders")]
    public static int Handle(CountOrders input) => OrderDays.Count(day => day.StartsWith(input.Month, StringComparison.Ordinal));
}
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/700-topology-and-deployment/712-server-database
```

Its output must contain:

```text
Database: sqlite
Counted 3 orders for 2026-12
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The name in `[Job("count-orders")]` and the namespace in `[assembly: JobNamespace("server-database")]` are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- Each database has its own package: `Acta.Postgres` with `UsePostgres`, `Acta.SqlServer` with `UseSqlServer`, `Acta.Sqlite` with `UseSqlite`. An application installs the one it runs on. `Acta.Postgres` also runs on CockroachDB and YugabyteDB, with no other registration; each needs settings of its own first, such as `READ COMMITTED` on CockroachDB: [Provider choice in the operator guide](https://github.com/acta-dotnet/acta/blob/main/docs/operator-guide.md#provider-choice).
- Use PostgreSQL or SQL Server when more than one process will claim work from the same namespace. SQLite is an embedded store for one machine.
- `MigrateOnStartup = true` is for your own machine: a start creates a PostgreSQL or SQL Server database that is missing, then Acta's schema and tables in it. SQLite creates the file.
- In production a deploy step runs `jobs migrate` before the workers start. The database must exist by then: `jobs migrate` creates Acta's schema and tables, never the database.

## Check yourself

1. The application moves from SQLite to PostgreSQL. Which lines change?
   - a) The handlers, because each database stores a job differently
   - b) The `Use...` line and the package behind it
   - c) Every `EnqueueAsync` call, which now needs a connection
   - Answer: b. Handlers, enqueues and reads go through `IJobs` and `JobContext`, which are the same on every database.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/700-topology-and-deployment/712-server-database/server-database.cs)

Verified with every Acta release

## Next

- [How to create Acta's tables from a deploy step](/learn/713-migrate-on-deploy.md)
