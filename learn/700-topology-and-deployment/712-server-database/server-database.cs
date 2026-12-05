// How to run Acta on PostgreSQL or SQL Server
// One line of `UseActa` says which database holds the jobs. The handler, the enqueue and the worker are the same
// lines on PostgreSQL, SQL Server and SQLite.
using Acta;
using Acta.Learn.ServerDatabase;
using Acta.Postgres;
using Acta.Sqlite;
using Acta.SqlServer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("server-database")]

var builder = Host.CreateApplicationBuilder(args);

// learn: Pick the database in one line
// Each call comes from its own package: `Acta.Postgres`, `Acta.SqlServer`, `Acta.Sqlite`. Install the one you run
// on; nothing else in the program changes with the database. The connection string is the one your application
// already has: on a server Acta keeps its tables beside yours, in a schema of their own, `acta` unless you name
// another. With nothing set the program runs on a SQLite file; start it with `--Database postgres` or
// `--Database sqlserver`, and `--ConnectionStrings:acta` followed by your connection string, to run it on a server.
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

// learn: end

using var host = builder.Build();
await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

var counted = await jobs.CallAsync(ServerDatabaseJobs.CountOrders(new CountOrders("2026-12")));
var stored = await jobs.GetAsync(counted.JobRef);

Console.WriteLine($"Database: {database}");
Console.WriteLine($"Counted {counted.ValueOrThrow()} orders for 2026-12; {stored!.JobRef} is {stored.Status} in {stored.JobNamespace}.");

await host.StopAsync();

namespace Acta.Learn.ServerDatabase
{
    public sealed record CountOrders(string Month);

    public static class CountOrdersJob
    {
        private static readonly string[] OrderDays = ["2026-11-28", "2026-12-01", "2026-12-03", "2026-12-04"];

        [Job("count-orders")]
        public static int Handle(CountOrders input) => OrderDays.Count(day => day.StartsWith(input.Month, StringComparison.Ordinal));
    }
}
