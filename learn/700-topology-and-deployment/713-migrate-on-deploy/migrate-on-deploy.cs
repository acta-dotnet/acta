// How to create Acta's tables from a deploy step
// With `MigrateOnStartup` left off, a start creates nothing. A deploy step runs the app's own binary with
// `jobs migrate`, and the workers start after it.
using System.Diagnostics;
using Acta;
using Acta.Learn.MigrateOnDeploy;
using Acta.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: JobNamespace("migrate-on-deploy")]

var builder = Host.CreateApplicationBuilder(args);
var file = Path.Combine(Path.GetTempPath(), "acta-migrate-on-deploy.db");
if (args.Length == 0)
{
    // A first deploy meets no database, so each run of this program starts without one.
    foreach (var suffix in new[] { "", "-wal", "-shm" })
    {
        File.Delete(file + suffix);
    }
}

builder.Services.AddActa(j =>
{
    // learn: 1. Leave MigrateOnStartup off
    // Without the option a start changes nothing in the database: it checks that Acta's tables and this build's jobs
    // are there, and refuses to start when they are not. The login the workers run under then needs no right to
    // create or alter a table.
    j.UseSqlite($"Data Source={file}");
    // learn: end
    j.AddWorker<MigrateOnDeployJobs>();
    j.AddCli();
});

using var host = builder.Build();

if (args.Length == 0)
{
    // learn: 2. Run the app's own binary with jobs migrate
    // `jobs migrate` runs the app with its own `Use...` line, so it reaches the database the workers use. It applies
    // Acta's migrations, deploys the app's jobs, and exits before any worker starts: exit code 0 says the database is
    // ready for this build. A pipeline runs it as its own step, before the new build starts and with the login that
    // may create tables. This program plays the pipeline: `StartSelf` starts this same binary with those arguments.
    using var migrate = StartSelf("jobs", "migrate");
    await migrate.WaitForExitAsync();
    Console.WriteLine($"jobs migrate exited with {migrate.ExitCode}");
    // learn: end

    // A pipeline stops at a step that fails, and so does this program.
    if (migrate.ExitCode != 0)
    {
        return;
    }
}

await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();

var handle = await jobs.EnqueueAsync(new SendReceipt("o-17"));
var sent = await handle.WaitAsync();
Console.WriteLine($"The worker started on the migrated database; send-receipt is {sent.Status}.");

await host.StopAsync();

// Starts this program again with other arguments, whether it was started as its own binary or through `dotnet`.
static Process StartSelf(params string[] arguments)
{
    var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
    if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
    {
        start.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
    }

    foreach (var argument in arguments)
    {
        start.ArgumentList.Add(argument);
    }

    return Process.Start(start)!;
}

namespace Acta.Learn.MigrateOnDeploy
{
    public sealed record SendReceipt(string OrderId);

    public static class SendReceiptJob
    {
        [Job("send-receipt")]
        public static void Handle(SendReceipt input) => Console.WriteLine($"Sent the receipt for {input.OrderId}");
    }
}
