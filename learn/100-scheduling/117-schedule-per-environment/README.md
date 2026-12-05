# How to run a schedule only in production

## Remember

- A schedule with `Environments` registers only where the app runs as one of them. A schedule with no list registers everywhere.
- The names are matched without regard to case against `JobsOptions.EnvironmentName`, which follows `DOTNET_ENVIRONMENT`, then `ASPNETCORE_ENVIRONMENT`, and is `Production` when neither is set. An app that forgets to set its environment therefore runs its production schedules.
- A different cadence per environment is two schedules with names of their own, because the expression is code.
- A job on a schedule runs across every deploy, for as long as the application lives. The name in `[Job("send-digest")]` and the namespace in `[assembly: JobNamespace("schedule-per-environment")]` are stored with every job. Treat both as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.

## Check yourself

**A schedule is declared with `Environments = ["production"]`. A developer starts the app on a laptop with no environment variable set. Does the schedule register?**

- No: a laptop is not production
- Yes: with nothing set, the environment is `Production`
- Only when a debugger is attached

<details><summary>Answer</summary>

Yes: with nothing set, the environment is `Production`. Set `DOTNET_ENVIRONMENT` on every machine that is not production.

</details>
