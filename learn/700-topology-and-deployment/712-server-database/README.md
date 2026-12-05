# How to run Acta on PostgreSQL or SQL Server

## Remember

- The name in `[Job("count-orders")]` and the namespace in `[assembly: JobNamespace("server-database")]` are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- Each database has its own package: `Acta.Postgres` with `UsePostgres`, `Acta.SqlServer` with `UseSqlServer`, `Acta.Sqlite` with `UseSqlite`. An application installs the one it runs on. `Acta.Postgres` also runs on CockroachDB and YugabyteDB, with no other registration.
- Use PostgreSQL or SQL Server when more than one process will claim work from the same namespace. SQLite is an embedded store for one machine.
- A server database must exist before Acta starts; Acta creates its own schema and tables in it, not the database. SQLite creates the file.
- `MigrateOnStartup = true` is for your own machine. In production a deploy step runs `jobs migrate` before the workers start.

## Check yourself

**The application moves from SQLite to PostgreSQL. Which lines change?**

- The handlers, because each database stores a job differently
- The `Use...` line and the package behind it
- Every `EnqueueAsync` call, which now needs a connection

<details><summary>Answer</summary>

The `Use...` line and the package behind it. Handlers, enqueues and reads go through `IJobs` and `JobContext`, which are the same on every database.

</details>
