# How to create Acta's tables from a deploy step

## Remember

- The name in `[Job("send-receipt")]` and the namespace in `[assembly: JobNamespace("migrate-on-deploy")]` are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- `jobs migrate` does two things: it applies Acta's migrations, then deploys the app's jobs. Run it before the new build starts. Locally it is `dotnet run -- jobs migrate`; on a container platform, run the same image with the arguments `jobs migrate` as a pre-deploy job.
- A second run changes nothing and exits 0, so the step is safe to run on every deploy.
- A server database must exist before the step runs: `jobs migrate` never creates a PostgreSQL or SQL Server database. SQLite creates the file.
- Hand the step its login through configuration, such as the `ConnectionStrings__acta` environment variable. Two logins keep table changes out of the running app: a deploy login that runs `jobs migrate`, and the workers' login with no right to change a table.
- A separate tool can call `SqliteMigrations.ApplyAsync`, `PostgresMigrations.ApplyAsync` or `SqlServerMigrations.ApplyAsync` for the tables alone. It deploys no job, so `jobs deploy` must still run before a worker starts.

## Check yourself

**A deploy pipeline calls `PostgresMigrations.ApplyAsync` from its own tool and then starts the new build. What happens?**

- The workers start and run jobs: the tables are all a worker needs
- The workers refuse to start, and the message names `jobs deploy`
- The workers start and deploy their jobs themselves

<details><summary>Answer</summary>

The workers refuse to start, and the message names `jobs deploy`. `ApplyAsync` creates Acta's tables and nothing else. A worker start writes no job definition; `jobs migrate` or `jobs deploy` does, and `jobs migrate` does both halves in one step.

</details>
