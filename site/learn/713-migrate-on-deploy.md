# How to create Acta's tables from a deploy step

With `MigrateOnStartup` left off, a start creates nothing. A deploy step runs the app's own binary with `jobs migrate`, and the workers start after it.

## 1. Leave MigrateOnStartup off

Without the option a start changes nothing in the database: it checks that Acta's tables and this build's jobs are there, and refuses to start when they are not. The login the workers run under then needs no right to create or alter a table.

The lines that matter:

```csharp
j.UseSqlite($"Data Source={file}");
```

In `migrate-on-deploy.cs` (excerpt):

```csharp
var builder = Host.CreateApplicationBuilder(args);
var file = Path.Combine(Path.GetTempPath(), "acta-migrate-on-deploy.db");

builder.Services.UseActa(j =>
{
    j.UseSqlite($"Data Source={file}");
    j.AddWorker<MigrateOnDeployJobs>();
});

using var host = builder.Build();
```

## 2. Run the app's own binary with jobs migrate

`jobs migrate` runs the app with its own `Use...` line, so it reaches the database the workers use. It applies Acta's migrations, deploys the app's jobs, and exits before any worker starts: exit code 0 says the database is ready for this build. A pipeline runs it as its own step, before the new build starts and with the login that may create tables. This program plays the pipeline and runs itself.

The lines that matter:

```csharp
using var migrate = Process.Start(Environment.ProcessPath!, ["jobs", "migrate"]);
await migrate.WaitForExitAsync();
Console.WriteLine($"jobs migrate exited with {migrate.ExitCode}");
```

In `migrate-on-deploy.cs` (excerpt):

```csharp
using var host = builder.Build();

if (args.Length == 0)
{
    using var migrate = Process.Start(Environment.ProcessPath!, ["jobs", "migrate"]);
    await migrate.WaitForExitAsync();
    Console.WriteLine($"jobs migrate exited with {migrate.ExitCode}");
}

await host.StartAsync();

var jobs = host.Services.GetRequiredService<IJobs>();
```

## 3. The job it acts on

`migrate-on-deploy.cs` (excerpt):

```csharp
public static class SendReceiptJob
{
    [Job("send-receipt")]
    public static void Handle(SendReceipt input) => Console.WriteLine($"Sent the receipt for {input.OrderId}");
}
```

## 4. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/700-topology-and-deployment/713-migrate-on-deploy
```

Its output must contain:

```text
applied 
added    send-receipt
jobs migrate exited with 0
send-receipt is Succeeded.
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- The name in `[Job("send-receipt")]` and the namespace in `[assembly: JobNamespace("migrate-on-deploy")]` are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `jobs migrate` does two things: it applies Acta's migrations, then deploys the app's jobs. Run it before the new build starts. Locally it is `dotnet run -- jobs migrate`; on a container platform, run the same image with the arguments `jobs migrate` as a pre-deploy job.
- A second run changes nothing and exits 0, so the step is safe to run on every deploy.
- A server database must exist before the step runs: `jobs migrate` never creates a PostgreSQL or SQL Server database. SQLite creates the file.
- Hand the step its login through configuration, such as the `ConnectionStrings__acta` environment variable. Two logins keep table changes out of the running app: a deploy login that runs `jobs migrate`, and the workers' login with no right to change a table.
- A separate tool can call `SqliteMigrations.ApplyAsync`, `PostgresMigrations.ApplyAsync` or `SqlServerMigrations.ApplyAsync` for the tables alone. It deploys no job, so `jobs deploy` must still run before a worker starts.

## Check yourself

1. A deploy pipeline calls `PostgresMigrations.ApplyAsync` from its own tool and then starts the new build. What happens?
   - a) The workers start and run jobs: the tables are all a worker needs
   - b) The workers refuse to start, and the message names `jobs deploy`
   - c) The workers start and deploy their jobs themselves
   - Answer: b. `ApplyAsync` creates Acta's tables and nothing else. A worker start writes no job definition; `jobs migrate` or `jobs deploy` does, and `jobs migrate` does both halves in one step.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/700-topology-and-deployment/713-migrate-on-deploy/migrate-on-deploy.cs)

Verified with every Acta release

## Next

- [How to enqueue from a process that runs no worker](/learn/701-enqueue-only.md)
