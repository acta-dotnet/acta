# How to run a schedule only in production

A schedule names the environments it registers in. The same build then sends its digest every morning in production and every minute where it is being tested, and nowhere by accident.

## 1. Name the environments on each schedule

The names are matched without regard to case against the environment the app runs as. A schedule with no list registers everywhere. The expression is code, so a cadence per environment is two schedules, each with a name of its own.

The lines that matter:

```csharp
[Job("send-digest")]
[Schedule("every-morning", "0 7 * * *", Environments = ["production"])]
[Schedule("every-minute", "1m", Environments = ["staging", "development"])]
public Task Handle(CancellationToken ct) => Task.CompletedTask;
```

In `schedule-per-environment.cs` (excerpt):

```csharp
public sealed class SendDigestJob
{
    [Job("send-digest")]
    [Schedule("every-morning", "0 7 * * *", Environments = ["production"])]
    [Schedule("every-minute", "1m", Environments = ["staging", "development"])]
    public Task Handle(CancellationToken ct) => Task.CompletedTask;
}
```

## 2. Tell Acta which environment this is

Acta reads `DOTNET_ENVIRONMENT`, then `ASPNETCORE_ENVIRONMENT`, and takes `Production` when neither is set. This line binds it to the host's own answer, so the two can never disagree.

The lines that matter:

```csharp
j.ConfigureOptions(o => o.EnvironmentName = builder.Environment.EnvironmentName);
```

In `schedule-per-environment.cs` (excerpt):

```csharp
j.UseSqlite($"Data Source={file}", db => db.MigrateOnStartup = true);
j.ConfigureOptions(o => o.EnvironmentName = builder.Environment.EnvironmentName);
j.AddWorker<SchedulePerEnvironmentJobs>();
```

## 3. Run it and check the output

From a clone of the repository, with the .NET 10 SDK:

```bash
dotnet run --project learn/100-scheduling/117-schedule-per-environment
```

Its output must contain:

```text
Staging registers: every-minute
Production registers: every-morning
```

Checked every release. Before each release, Acta Verify runs this program and checks that its output contains these lines.

## Remember

- A schedule with `Environments` registers only where the app runs as one of them. A schedule with no list registers everywhere.
- The names are matched without regard to case against `JobsOptions.EnvironmentName`, which follows `DOTNET_ENVIRONMENT`, then `ASPNETCORE_ENVIRONMENT`, and is `Production` when neither is set. An app that forgets to set its environment therefore runs its production schedules.
- A different cadence per environment is two schedules with names of their own, because the expression is code.
- A job on a schedule runs across every deploy, for as long as the application lives. The name in `[Job("send-digest")]` and the namespace in `[assembly: JobNamespace("schedule-per-environment")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

## Check yourself

1. A schedule is declared with `Environments = ["production"]`. A developer starts the app on a laptop with no environment variable set. Does the schedule register?
   - a) No: a laptop is not production
   - b) Yes: with nothing set, the environment is `Production`
   - c) Only when a debugger is attached
   - Answer: b. Set `DOTNET_ENVIRONMENT` on every machine that is not production.

[View complete source on GitHub](https://github.com/acta-dotnet/acta/blob/main/learn/100-scheduling/117-schedule-per-environment/schedule-per-environment.cs)

Verified with every Acta release

## Next

- [How to give a schedule a first and a last day](/learn/118-schedule-start-and-end.md)
