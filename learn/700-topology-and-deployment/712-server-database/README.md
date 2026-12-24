# How to run Acta on PostgreSQL or SQL Server

## Remember

- The name in `[Job("count-orders")]` and the namespace in `[assembly: JobNamespace("server-database")]` are stored with every job. Treat them as permanent once jobs exist under them: a job stored under a name no handler carries stays Ready, and nothing runs it.
- Each database has its own package: `Acta.Postgres` with `UsePostgres`, `Acta.SqlServer` with `UseSqlServer`, `Acta.Sqlite` with `UseSqlite`. An application installs the one it runs on. `Acta.Postgres` also runs on CockroachDB and YugabyteDB, with no other registration; each needs settings of its own first, such as `READ COMMITTED` on CockroachDB: [Provider choice in the operator guide](../../../docs/operator-guide.md#provider-choice).
- Use PostgreSQL or SQL Server when more than one process will claim work from the same namespace. SQLite is an embedded store for one machine.
- Under `MigrateOnStartup = true` a start creates a PostgreSQL or SQL Server database that is missing, then Acta's schema and tables in it, so its login needs the right to. SQLite creates the file.
- Where a deploy step or a DBA applies migrations, that step runs `jobs migrate` before the workers start. The database must exist by then: `jobs migrate` creates Acta's schema and tables, never the database.

## Check yourself

**The application moves from SQLite to PostgreSQL. Which lines change?**

- The handlers, because each database stores a job differently
- The `Use...` line and the package behind it
- Every `EnqueueAsync` call, which now needs a connection

<details><summary>Answer</summary>

The `Use...` line and the package behind it. Handlers, enqueues and reads go through `IJobs` and `JobContext`, which are the same on every database.

</details>
