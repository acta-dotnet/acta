# Contributing and local development

What Acta is and how to use it: the [README](./README.md) and [docs/](./docs/README.md).
This page is for working on the repository.

> **Contributions:** bug reports, issues, and discussions are very welcome. Code PRs are paused for now; please open an issue before sending one so we can talk it through first. Exceptions are possible case by case.

## Prerequisites

Two tiers, depending on what you are doing:

| Goal | You need |
|---|---|
| Run how-tos, demos, and Anvil on SQLite | The .NET 10 SDK pinned in `global.json`. Nothing else. (Building `Acta.Dashboard`, the embedded dashboard UI, additionally needs Node.js 20.19+ or 22.12+; everything else, `Acta.AspNetCore` included, builds without it.) |
| Full contributor checks (providers, dashboard, PR-ready) | Also Docker (Postgres, SQL Server containers) and Node.js with npm: 20.19+ or 22.12+ builds `Acta.Dashboard`, and its tests need 22.22.2+ or 24.15+ (CI uses 22). |

Setup failures are tabled in [Local setup problems](#local-setup-problems).

## Five-minute SQLite path

How-tos and demos default to embedded **SQLite**: no server, no connection string, no Docker.

```bash
dotnet run --project learn/000-fundamentals/002-job-input
```

SQLite creates the database file on first connection (`acta-local.db` under `%TEMP%` / `$TMPDIR` / `/tmp`) and applies migrations on startup.

## PostgreSQL / SQL Server setup

One complete sequence per shell.
Note that `.env` is read by **Docker Compose only**; the .NET process reads real environment variables (or `ConnectionStrings:acta`), so exporting them is not optional.

Bash:

```bash
docker compose up -d --wait                # Postgres, SQL Server on 127.0.0.1
export ACTA_LOCAL_PROVIDER=postgres        # or sqlserver; without this, how-tos stay on SQLite
export ACTA_TEST_PG="Host=127.0.0.1;Port=5432;Database=acta-dev;Username=postgres;Password=AbitMOREsecure_PASSWORD"
export ACTA_TEST_MSSQL="Server=127.0.0.1,1433;Initial Catalog=acta-dev;User=sa;Password=AbitMOREsecure_PASSWORD;TrustServerCertificate=true"
dotnet run --project learn/000-fundamentals/002-job-input
```

PowerShell:

```powershell
docker compose up -d --wait
$env:ACTA_LOCAL_PROVIDER = "postgres"      # or sqlserver; without this, how-tos stay on SQLite
$env:ACTA_TEST_PG = "Host=127.0.0.1;Port=5432;Database=acta-dev;Username=postgres;Password=AbitMOREsecure_PASSWORD"
$env:ACTA_TEST_MSSQL = "Server=127.0.0.1,1433;Initial Catalog=acta-dev;User=sa;Password=AbitMOREsecure_PASSWORD;TrustServerCertificate=true"
dotnet run --project learn/000-fundamentals/002-job-input
```

Postgres and SQL Server authenticate with a password locally (parity with production); connection strings come only from environment variables or `ConnectionStrings:acta`.
Nothing is hardcoded.

Docker notes (all optional):

* `docker compose up -d postgres` starts a subset; skip services you already run locally.
* `docker compose ps` shows container health; SQL Server needs ~20-30 s to become healthy on first start.
* Already running your own Postgres / SQL Server?
  Don't start the containers; point `ACTA_TEST_PG` / `ACTA_TEST_MSSQL` at your instances instead.
  Compose runs PostgreSQL with `max_connections=500`, and a PostgreSQL of your own needs the same for the conformance suites, which run in parallel.
* Default host ports taken?
  Set `ACTA_PG_PORT` / `ACTA_MSSQL_PORT` in `.env` before `docker compose up`, and adjust the connection strings to match.
  Passwords override via `ACTA_POSTGRES_PASSWORD` / `ACTA_MSSQL_SA_PASSWORD`.

| Variable | Used by | Purpose |
|---|---|---|
| `ConnectionStrings:acta` / `ConnectionStrings__acta` | apps, demos, how-tos | primary connection override |
| `ACTA_TEST_PG` / `ACTA_TEST_MSSQL` | apps + conformance tests | provider connection string |
| `ACTA_TEST_MSSQL_RCSI` | SQL Server conformance tests | `off` runs the suite with `READ_COMMITTED_SNAPSHOT` off, against the `ACTA_TEST_MSSQL` catalog name plus `-rcsioff`, which each run drops and provisions afresh |
| `ACTA_LOCAL_PROVIDER` | how-tos, demos | provider selector; SQLite default, `postgres` or `sqlserver` to opt in |

Maintainer / CI variables: `ACTA_EMIT_DOCS` (regenerate conformance contract docs), `ACTA_EMIT_API` (regenerate the public API baseline), `ACTA_EMIT_OPENAPI` (regenerate `docs/reference/openapi.json` and `docs/reference/openapi-3.0.json`), `ACTA_AOT_PUBLISH_TEST`, `ACTA_TEST_DOTNET_MAJOR` (the runtime major a run that rolls its test hosts forward must start on), `ActaFloors` and `ActaSqlClientVersion` ([Other dependency versions](#other-dependency-versions)), `ASPNETCORE_ENVIRONMENT`.
Compose binds SQL Server to IPv4 loopback only, so connection strings name `127.0.0.1`, not `localhost` (`.env.example` has the full set).

## Local setup problems

What goes wrong on a fresh machine, and the fix for each.

| Symptom | Cause | Fix |
|---|---|---|
| A how-to/Anvil demands `ACTA_TEST_PG` though you wanted SQLite | Stale `ACTA_LOCAL_PROVIDER=postgres` in your shell or a copied `.env` | Unset `ACTA_LOCAL_PROVIDER` (SQLite is the default when it is unset) |
| `docker compose up` fails: cannot connect to the daemon | Docker Desktop / dockerd not running | Start it, or skip Docker entirely; the SQLite path needs none |
| Compose fails: port 5432/1433 already allocated | You already run a server on that port | Reuse yours via `ACTA_TEST_PG` / `ACTA_TEST_MSSQL`, or set `ACTA_PG_PORT` / `ACTA_MSSQL_PORT` in `.env` |
| SQL Server container unhealthy or login fails right after start | ~20–30 s startup; password must satisfy complexity policy; memory capped at `MSSQL_MEMORY_LIMIT_MB: 8192` | Wait for `healthy` in `docker compose ps`; keep any `ACTA_MSSQL_SA_PASSWORD` override complex |
| Postgres `28P01: password authentication failed` | Connection string password differs from the one the volume was initialized with | Match `.env.example`, or re-init: `docker compose down -v` then `up -d` (destroys the container's data) |
| Anvil exits at start: port 5059 taken | Another Anvil (or app) is listening on 5059 | Close it, then rerun `dotnet run --project anvil/Anvil` |
| Reset local SQLite state | One temp-file database per machine | Delete `acta-local*.db` in `%TEMP%` (Windows) / `$TMPDIR` or `/tmp` (macOS/Linux) |

How-tos, demos, and Anvil pick their database through `UseLocalDatabase(...)`, in this order: an explicit provider argument, `Acta:Provider`, `ACTA_LOCAL_PROVIDER`, then SQLite.
For Postgres or SQL Server, set `ACTA_LOCAL_PROVIDER` and provide `ConnectionStrings:acta`, `ACTA_TEST_PG`, or `ACTA_TEST_MSSQL`.
## Database lifecycle: create, migrate, reset, destroy

**Create.**
SQLite creates its file on first connection.
Against Postgres / SQL Server, the local samples create the named database (`acta-dev`) when it is absent and apply migrations, because `MigrateOnStartup` is enabled in dev; the login therefore needs database-creation permission.
Provider tests create the separate `acta-test` database and apply its `acta_test` schema automatically on first run.
`tests/Acta.Tests.EntityFrameworkCore` creates `acta-test-ef` beside it on the same server, with Acta's `acta` schema and its own shop tables, and keeps it between runs; on SQLite it takes a temp file for the run and deletes it.

**Schemas.**
The default schema is `acta`: demos, manual dev, and your own deployments install there, in the `acta-dev` database.
The conformance suite runs in the `acta-test` database under its own `acta_test` schema, kept distinct so its append-only rows and its guarded reset never touch demo or dev data.

**Reset SQLite.**
Stop any running how-to/demo/Anvil processes first (they hold the file), then delete `acta-local*.db` including the `-wal` and `-shm` sidecar files from your temp directory.

**Reset the test schema (Postgres / SQL Server).**
The guarded helper is the explicit `ResetActaTestSchema` fact in `tests/Acta.Tests.Conformance.Postgres/DatabaseSetup.cs` and `tests/Acta.Tests.Conformance.SqlServer/DatabaseSetup.cs` (marked `[Fact(Explicit = true)]`; run it from your IDE's test runner, or with the xunit v3 in-process runner: `dotnet run --project tests/Acta.Tests.Conformance.Postgres -c Release -- -explicit only -method "*DatabaseSetup.ResetActaTestSchema*"`; `dotnet test --filter` cannot flip the explicit option and discovers nothing to run).
It refuses any database name not on its whitelist (`acta-test`), so `acta-dev` can never be reset by it.
Run it when accumulated append-only rows get unwieldy or after a destructive schema change.

**Namespace id budget (Postgres / SQL Server).**
`namespaces.namespace_id` is an `int` IDENTITY/sequence column, and the shared `acta_test` schema is append-only, so ids are never reclaimed between runs.
At 32 bits the suite never spends them on its own; `tests/Acta.Tests.Conformance/Testing/NamespaceIdBudget.cs` keeps a guard that fails the bootstrap when the space is nearly gone, and if it fires, suspect an allocator defect first.
To reset, drop the whole `acta-test` database - not just the schema, since `EnsureDatabaseAndApplyAsync` recreates the database and reapplies the schema on the next run - and never `acta-dev`:

```bash
docker compose exec -T postgres psql -U postgres -d acta-dev -c 'DROP DATABASE IF EXISTS "acta-test";'
docker compose exec -T sqlserver /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "<sa-password>" -C -b -Q "ALTER DATABASE [acta-test] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [acta-test];"
```

If the Postgres drop reports `acta-test` is in use, terminate its open backends against it first, then retry.

**Destroy everything.**
The disposable-container reset:

```bash
docker compose down -v        # WARNING: -v deletes BOTH database volumes (Postgres and SQL Server)
docker compose up -d --wait
```

**Not a database reset:** `dotnet run --project tools/Acta.Emit -- schema reset --force` deletes migration *source files* and the schema snapshot in the repository; it never touches a running database, and it is refused once a release has shipped.

## Test matrix

The fast unit gate and the SQLite conformance leg (no Docker):

```bash
dotnet test tests/Acta.Tests/Acta.Tests.csproj
dotnet test tests/Acta.Tests.Conformance.Sqlite
```

Full suite, CI-equivalent (needs the containers healthy; `tests/Acta.runsettings` supplies the `ACTA_TEST_*` values, which is why CI exports none):

```bash
docker compose up -d --wait --wait-timeout 300
dotnet test Acta.slnx -c Release --settings tests/Acta.runsettings --filter "FullyQualifiedName!~Acta.Tests.EntityFrameworkCore."
dotnet test tests/Acta.Tests.EntityFrameworkCore -c Release --settings tests/Acta.runsettings
dotnet test learn/Learn.slnx -c Release --settings tests/Acta.runsettings
```

One SQL Server suite runs against an instance at a time, because its deadlock counter is instance-wide (see [Tests and time](#tests-and-time)).
`dotnet test Acta.slnx` runs its test projects at once, and both `Acta.Tests.Conformance.SqlServer` and `Acta.Tests.EntityFrameworkCore` use SQL Server, so the solution-wide run filters the EF Core tests out and they run on their own after it, in CI as here.

### Other dependency versions

A pin in `Directory.Packages.props` can hold two versions: `Version` is what the repository runs on, and `Floor` is what the packages declare and are compiled against ([the rule for a floor](./docs/compatibility-and-support.md#dependency-minimums)).
Two environment variables, which the build reads as properties, put a run on other versions:

```bash
ActaFloors=true dotnet test tests/Acta.Tests
ActaFloors=true dotnet test tests/Acta.Tests.Conformance.SqlServer --settings tests/Acta.runsettings
ActaSqlClientVersion=7.1.2 dotnet test tests/Acta.Tests.Conformance.SqlServer --settings tests/Acta.runsettings
```

The first two are the floor run, which CI repeats on every change.
The third runs the shipped provider, still on its floor, under another SQL Server driver.
A test fails when the run loaded a driver other than the one these name, so set the variable for the build too when it is a separate command.

### Other PostgreSQL servers

CockroachDB and YugabyteDB speak PostgreSQL's protocol, so the PostgreSQL conformance project runs against them too.
`docker-compose.yml` starts each only when named, and a settings file beside `tests/Acta.runsettings` carries only the `ACTA_TEST_PG` that reaches it, so such a run touches no other container:

| Server | Start | Settings |
|---|---|---|
| CockroachDB, one node | `docker compose up -d --wait cockroach` | `tests/Acta.cockroach.runsettings` |
| YugabyteDB, one node | `docker compose up -d --wait yugabyte` | `tests/Acta.yugabyte.runsettings` |
| CockroachDB, three nodes | `docker compose up -d --wait cockroach-n1 cockroach-n2 cockroach-n3` | `tests/Acta.cockroach-cluster.runsettings` |
| YugabyteDB, three nodes | `docker compose up -d --wait yugabyte-n1 yugabyte-n2 yugabyte-n3` | `tests/Acta.yugabyte-cluster.runsettings` |

```bash
dotnet test tests/Acta.Tests.Conformance.Postgres -c Release --settings tests/Acta.cockroach.runsettings
```

- Naming services starts only those; `--profile cockroach` (or `yugabyte`, `cockroach-cluster`, `yugabyte-cluster`) starts a profile's services with the default ones.
  `docker compose rm -sfv <services>` removes them and their data.
- CockroachDB's default isolation is SERIALIZABLE, so its settings file makes READ COMMITTED the session default.
  YugabyteDB runs READ COMMITTED by default.
- A cluster's settings file names its three nodes and spreads the sessions over them.
  It sets `Host Recheck Seconds=0`, because Npgsql otherwise answers "No suitable host was found" for ten seconds after one host fails.
- A spec asks `IntegrationConfig.PostgresServer` which server it runs on.
  A spec that captures plans through PostgreSQL's `auto_explain` skips on the other two, and the fixture keeps the product's retry there ([Tests and time](#tests-and-time)).
  On a YugabyteDB cluster `LockWaitProbe` polls each host in the connection string with the blocker's transaction id, because `pg_stat_activity` is node-local.
- `tests/Acta.countdown.runsettings` runs the PostgreSQL and SQL Server suites in databases named `acta-countdown`, with `ACTA_TEST_PG_IDS=countdown` and `ACTA_TEST_MSSQL_IDS=countdown`: every schema the fixture installs hands out ids counting down, as a server whose ids follow no commit order may, so a rule that reads id order as write order fails there.
  PostgreSQL counts down `jobs`, `events` and `alerts`; SQL Server counts down `jobs`, the only ids it draws from a sequence.
- `.env.example` lists the host port variables.

See [Testing custom jobs](./docs/developer-guide.md#testing-custom-jobs) for the test taxonomy and [Schema migrations](#schema-migrations) for the migration workflow.

### Tests and time

A test passes or fails on what the code did, never on how fast the machine ran it.
CI runs the test assemblies at once on four vCPUs shared with the databases, so any statement, timer, or continuation can be seconds late.

- A wait that guards a hang is bounded by `SpecWaits.Gate` (60 s) or `SpecWaits.Converge` (90 s) in conformance specs, and by at least 30 s in unit tests; a passing run leaves at its first success.
- An elapsed-time assertion is allowed only where the duration is the fact and the broken behaviour is slower on every trial: take the fastest of several trials, or count what happened (writes, reserves) instead of milliseconds.
- A timing condition a fact needs, such as a reserve landing inside its window, is checked from the database clock after the act; a trial where it did not hold is repeated up to the guard, never judged.
- A fact that waits for something polls until the end state holds (`SpecWaits.RepeatUntilAsync`), not for a fixed number of tries, ticks, or sweeps: READPAST and SKIP LOCKED claims skip rows a neighbour holds for a moment.
- A heartbeat whose effect a spec asserts is one the store answered (`RunAnsweredHeartbeatAsync`).
- A schedule admission runs on a `FakeClock` (`FakeClock.AtRealMinute()`) or on parked slots, never on the real clock, where a five-minute boundary can fall inside the test.
- A spec synchronizes on signals (a `TaskCompletionSource`, a probe gate, `LockWaitProbe`), never on a sleep followed by an assumption.
- A catch names the errors the step expects and repeats transient ones (`IConformanceFixture.IsTransient`); a catch-all reads a deadlock victim as an outcome.
- On PostgreSQL and SQL Server a test never repeats a deadlock: their fixtures run with `DeadlockRetryAttempts = 1`, and `DeadlockCensusSpec` fails the run when the server's deadlock counter moved.
  Fix the lock order; schema work in a test goes through `TestDdl`, one batch at a time, and any spec that creates or drops schemas or alters database settings in the shared test database declares `[Collection(SchemaDdlAlone.Name)]` so it runs after parallel specs and before the deadlock census.
  On SQL Server the counter is instance-wide, so run one SQL Server suite per instance at a time.
  On CockroachDB and YugabyteDB a conflict that only a retry clears is part of normal running, so the fixture keeps the product's retry there and runs its own schema work again from its start after one.
  The census still fails a CockroachDB run on any deadlock the cluster counted, so one suite runs per cluster at a time there too, and it skips on YugabyteDB, whose counters record none of the deadlocks it breaks.
- A fact that needs real time to have passed, a stored instant moving on or a runway running out, waits with `SpecWaits.OutlastAsync`, never on a timer alone: a timer can end early, on Windows by a whole clock tick.
- A real timer is armed after the setup it would race, not before, and a probe that holds a handler while the fact acts keeps the framework's five-minute timeout (`chaos-holding`).

To check a change against a starved runner, pin the full suite's commands in [Test matrix](#test-matrix) to two cores and run them several times: prefix each with `taskset -c 0,1` on Linux, or with `start "" /affinity 3 /wait /b` from `cmd` on Windows.

### Tests that run in parallel

The conformance suites run their classes at once against one schema that no test cleans, so a test shares every table with the rest of the run and with the rows earlier runs left behind.
A test owns what it created and reaches it only by an identifier nothing else can hold.

- `ActaTestBase` gives each test its own namespace, `TestNamespace`, and a token, `TestId`.
  Whatever a namespace scopes (jobs, definitions, schedules, lanes, rate meters, its calendars) is isolated by working in `TestNamespace`.
- A name or key the test invents is `Unique("name")`, which appends `TestId`: an idempotency, correlation, concurrency or lock key, a tenant, a lane, a calendar family, a definition registered at run time, a second namespace.
  One token then finds every row a test left, which a bare literal or a fresh Guid does not give.
- `Unique` is required where no namespace scopes the name, or where a sweep of every namespace reads it: `locks.lock_key`, the caller's own key that a test hands a lock, a concurrency slot or a rate meter, tenants, calendars in the shared `sys` namespace, an outbox table.
- A numeric id is one the database returned: the enqueue's answer, a seeded row, a lookup by name.
  A literal `1` or `42` is some other test's row.
- An id that must not exist is the id of a row the test created and then removed (enqueue, run, expire through retention), since the database never gives it out again.
  A read may also use `long.MaxValue`, which no identity reaches.
  A write is never keyed by an invented id.
- A literal identifier is right in two places: a job, schedule, signal or lock name that the compiled test manifest or a handler declares, used inside the test's namespace, and a unit test on a scripted or fake session, which has no database.
- An assertion reads the test's own rows, filtered by its namespace id, a job id, or a `Unique` key.
  A count or a list over a whole table also holds the neighbours' rows.
- A test changes only rows it created: a delete or an update is keyed by the test's own ids, never by a predicate another test's rows can match.
- State outside the rows, such as a static gate or counter in a test job, is keyed by `TestNamespace` or the job id, since two tests run the same handler at once.
- A fact that needs a table to itself (a row lock held until another session waits on it, a race with deadlock retry off) overrides `OwnSchema` and runs on a schema of its own.
- A spec that names a ledger or counts its rows never uses the shared schema, whose one ledger every deploy in the run shares: it overrides `OwnLedger`, which gives its class a schema of its own on SQLite too.
- A file or a folder a test creates in the temp folder is named `acta-<kind>-<guid>`, the guid in its 32-digit form (`acta-cli-read-0f3c….db`).
  `TempLeftovers` removes entries of that shape that earlier runs left, as a suite starts: a killed run, or a SQLite file still open when its process ends, cleans nothing.
- A runtime spec deploys only the test jobs it names: `[Deploys("add-numbers")]` on the class, and `JobsOf<TSpec>` as its manifest.
  Every test deploys its catalog into its own namespace, so the whole test manifest would be written once per fact.
  The list holds every job a fact enqueues, reads, or starts as a child, and the scheduled job a fact needs a schedule from.
  `SpecCatalogTests` refuses a spec that takes the whole manifest.
- A write in the shared `sys` namespace, such as a shared calendar's draft, publication or archive, takes the schedule lock every deploy in the schema shares, so it holds up every test that is starting.
  Keep such facts few, as `CalendarSharedScopeSpec` does, and hold every other calendar rule on a calendar of the test's own namespace.

## Dashboard development

The dashboard is a Svelte app in `src/Acta.Dashboard/DashboardApp`:

```bash
cd src/Acta.Dashboard/DashboardApp
npm ci
npm test                 # helpers + component tests
npm run build            # emits the hashed assets the .NET build embeds
npm run size             # holds the bundle to its budget; CI runs this after the build
```

`npm run test:smoke` builds the dashboard and runs the Playwright smoke against that bundle, which it serves itself, with the API mocked; run `npx playwright install chromium` once first.
It also scans the states it stages for accessibility; `src/Acta.Dashboard/DESIGN.md` holds the rules.
The .NET build of `Acta.Dashboard` runs the npm build automatically; pass `-p:ActaDashboardSkipNpm=true` to skip it when you have not touched the dashboard.
Restart any running host after `npm run build` to pick up new assets.

The dist is embedded, deflated, in the `Acta.Dashboard` assembly, so bundle size drives package size, and the dashboard ships as one JS file on purpose.
`npm run size` fails when the bundle grows past its budget; `scripts/size-budget.mjs` carries both the budget and the reasoning behind the single-file build.

## Schema migrations

The table models in `src/Acta.SchemaModel/Entities/` are the authority for tables, and the routine and view sources beside their operations and under `src/Acta/Schema/Views/` are the authority for bodies.
`tools/Acta.Emit` writes the committed migrations from both.

- A migration is `src/Acta.{Provider}/Migrations/M{yyyyMMddHHmmss}_{name}.sql`: the UTC instant of the `schema add` that wrote it, then a snake_case name.
  One run writes one instant for every provider.
- The datetime is the version and name order is apply order.
  A name is used once; `ProviderMigrationOwnershipTests` holds the rule.
- A migration carries its tables, then its changed routines, then its changed views, then its own history row.
  Editing a routine or view is a migration like any other change.
- The history table `migrations` holds `name`, `applied_at_utc` and `content_hash`.
  A migration's own history row writes `{{content_hash}}`, which the runner fills with the lowercase hex SHA-256 of the file as shipped (UTF-8, LF line endings, tokens unfilled) and the published script with NULL.
  Nothing compares the hash, so a DBA may adapt the applied script and the history still names what ran.
- Every start checks the history, whether or not the host applies migrations: no readable history means not provisioned, a shipped migration with no row means run the script, and rows this build does not ship are tolerated, so an older worker starts against a newer database.
  It reads names, not bodies.
- From 1.0.0 the history is frozen: a change ships as an additive migration that keeps a rolling deploy working, never a rename, drop, retype, or re-cut baseline ([freeze policy](./docs/compatibility-and-support.md#freeze-policy)).
  The tool refuses the breaks it can read ([What a release shipped](#what-a-release-shipped)).

Every statement carries its own existence guard, because the published schema script concatenates every migration and runs them all, so the guards are what let one file serve a fresh install and an upgrade:

| Change | PostgreSQL | SQL Server | SQLite |
| --- | --- | --- | --- |
| Add table or index | `IF NOT EXISTS` | `IF OBJECT_ID(...) IS NULL`, `IF NOT EXISTS (SELECT 1 FROM sys.indexes ...)` | `IF NOT EXISTS` |
| Add column | `ADD COLUMN IF NOT EXISTS` | `IF COL_LENGTH('schema.table','col') IS NULL` | the table-rebuild idiom, guarded on the new table |

Routine and view statements need no guard: `CREATE OR REPLACE`, `CREATE OR ALTER`, and SQLite's drop-then-create are idempotent as written.
On PostgreSQL `CREATE OR REPLACE` cannot change a function's parameters and result or take a column from a view, so a second run of the script would fail at an earlier definition.
The script emitter (`ProvisionScriptEmitter`) publishes earlier PostgreSQL view and routine definitions behind catalog existence guards, keeping fresh installs in order and DBA grants intact; CockroachDB's script, whose PL/pgSQL runs no DDL, leaves them out.
`PostgresObjectRedefinitionTests` checks redefinition safety.

`schema add` emits existence-guarded `ALTER TABLE` statements on PostgreSQL (`ADD COLUMN IF NOT EXISTS` and catalog-guarded constraints) and SQL Server (`COL_LENGTH` / `OBJECT_ID(..., N'C')` / `OBJECT_ID(..., N'F')`).
SQLite cannot add a check or foreign key by `ALTER TABLE` and still needs the table-rebuild idiom; run each provider's full schema script twice to verify idempotency.

Adding one:

1. Change the source: a table model, a routine body beside its operation, or a view under `src/Acta/Schema/Views/`.
2. Run `dotnet run --project tools/Acta.Emit -- schema add --name <snake_case_name>`.
   It writes the migration for every provider, saves `src/Acta.SchemaModel/schema-snapshot.json`, regenerates the reference docs and schema scripts, and prints a `WARNING` or `TODO` for what it will not guess: removed, renamed, or retyped columns, synthetic checks, backfills, and a routine or view that disappeared.
   Where the change takes away something a release shipped, it names each break and writes nothing.
3. Hand-edit every `WARNING` and `TODO`, keep the three dialects equivalent, and write `{{schema}}` for the schema prefix.
   A PostgreSQL view change may only append columns.
4. Rebuild (migrations are embedded resources), run `dotnet run --project tools/Acta.Emit -- check`, and commit the migrations with the snapshot and the regenerated docs.

To redo a migration that has not shipped, `git checkout` the snapshot it was cut from and run `schema add --name <its name> --force`.
`BaselineInstallSpec` applies the whole history to a fresh database and compares its tables and columns with the model, and each `*ProvisionScriptSpec` runs its published script twice, so a hand edit that drifts or loses a guard fails the suite.

### What a release shipped

A worker of every 1.x release runs on the database the newest release migrated, so what a release shipped stays as it shipped.
`src/Acta.SchemaModel/schema-released.json` records it, as far as an earlier worker depends on it: each migration by its content hash, each table's key, columns and indexes, each routine's parameters and, on PostgreSQL, its result, and each SQL Server table type.
`schema add`, `schema release` and `check` name each break and refuse the tree:

| Released | Refused |
| --- | --- |
| Table | removed |
| Column | removed; type, size, nullability, default, generated expression or case rule changed |
| Primary key | changed |
| Index | removed, on any provider that has it; made unique or not unique; its filter changed; its key columns changed, except that an index that is not unique may take more after them |
| PostgreSQL routine | removed; parameters or result changed |
| SQL Server routine | removed; parameters changed |
| SQL Server table type | removed or changed |
| Migration file | edited, removed or re-cut |
| New column on a released table | `NOT NULL` with no default |

A routine that needs another shape ships under a new name beside the old one, which stays for the workers that call it.
A routine file creates one routine, under the file's name.
An index is repaired in place within its row above: its included columns and its sort order are free, and one that is not unique may take key columns after the ones it has.
What stays is what an earlier statement names: an index in a hint, on SQL Server with the key columns it seeks on, and a unique index's key columns and filter in a conflict clause.
A storage setting that no statement depends on, an identity's cache size or a SQL Server fill factor, is not recorded and may be tuned.
A refusal that is wrong for a change is cured in the rule, in `ReleasedContract`, where a reviewer reads it, and never in the file.

The file cannot vouch for its own rewrite, so `check` and `schema release` also read the newest stable release tag that HEAD descends from, through git, which a branch cannot change.
Every migration that tag holds stands in the tree unchanged, and the tag's own `schema-released.json`, which every tag from 1.0.1 holds, is kept the way the tree's is.
A pre-release tag is never that tag.
A stable tag on HEAD itself is not either while the paths the contract is read from hold no uncommitted change: that commit is the release being made, and it is checked against the release before it.
A checkout without the tags stops the check: `git fetch --tags` cures it, with `--unshallow` in a shallow clone.

`schema release` writes the file from the tree, once per release, in the candidate ([Releasing](#releasing)).
A release records everything it ships, or what it added is unprotected in the next cycle.
`check --release` therefore fails while the file differs from what the tree ships, and so does plain `check` on the commit a stable release tag points at, which stops the tag's own CI run before it publishes.
`check` also fails while a migration that tag does not hold still carries a `WARNING` or `TODO` line.
Once the file stands, `schema reset` is refused, and so is `schema add --force` on a released migration's name.

The tool reads names and shapes, and the rest is the reviewer's:

- What a migration's hand-written statements do: the tool reads the model and the routine files, never a migration's SQL.
- A new check, unique index or foreign key that rejects a row an earlier worker writes.
- A SQL Server routine's result columns.
  PostgreSQL's are checked, and one C# reader reads both.
- What a routine means: the same parameters with another effect.
- What a repaired index does to the plan of an earlier statement that reads it.
- A view's columns.
  PostgreSQL itself refuses all but an appended column, and `OperatorViewSpec` pins the columns of all three dialects.
- Persisted codes, whose every id and text `PersistedCodeContractTests` pins, and readers before writers for a new code.

These rest on the release step that runs the previous release's worker against the new database ([After publishing](#after-publishing)).

Persisted-code changes are family-scoped: annotated byte-backed enums are authoritative, and the rules for a family's name and ids are in [architecture decisions](./docs/architecture-decisions.md), "Codes".
A code is only ever appended: never rename or renumber one, reuse a retired or reserved identity, assign `255` in a closed family, or derive behavior from numeric order outside the three ordered families.
Never perform a blind numeric replacement: update symbolic SQL literals (`/* Type.Member */`) by the member each comment names, regenerate docs/schema artifacts, and run all provider code-policy tests.
Adding a value needs no table change, because no CHECK limits a column to the codes it knows (a shape CHECK binds only the codes it names) and an unknown id decodes as the family's id-0 member, but it does ship a migration: the operator views decode every code by name.
A job priority is the exception: `ck_jobs_state_priority_band` and the two checks on `definitions` list the bands, so a new band changes them in the migration that teaches the claim routines to seek it.
A value that changes engine behaviour ships readers first and writers a release later.

## How-tos

Every program in a numbered band under `learn/` is a how-to, and its page on useacta.net/learn is generated from the program: nothing about a how-to is written anywhere else.
Git does not hold the pages.
`dotnet run --project tools/Acta.Emit -- docs` writes them under `site/learn/`, which is what to run before serving the `site` folder to look at it, and `-- site` writes them and packs the site for publishing ([Releasing](#releasing)).

- **Title and summary.**
  One source file of the program opens with a comment whose first line starts `// How to` and names the task; the comment lines under it are the summary.
  A file the first-job guide shows keeps its `// File:` line above them.
- **Steps.**
  `// learn: <step title>` opens a step and `// learn: end` closes it.
  The comment lines directly under the opening line are the step's explanation, and the lines between are the ones the page emphasises.
  A number before the title, `// learn: 2. <title>`, places the step among the others.
  Every how-to marks at least one step.
  A page shows a step inside the type, or the opening statements, it stands in, cut to whole statements when that is long.
- **Rules and questions.**
  `## Remember` in the how-to's `README.md` lists the rules the task depends on.
  `## Check yourself` holds questions: the question in bold, its options as a list, and a `<details><summary>Answer</summary>` block that opens with the right option's own words and a full stop, then says why.
- **Setting cards.**
  A page marks each `[Job]` or `[Schedule]` setting its code shows, and the mark opens that setting's card from the settings in `site/assets/learn.js`.
  A setting a how-to shows needs its name in `Settings` in `tools/Acta.Emit/Features/Learn/CSharpColour.cs` and its card in `learn.js`: `Acta.Emit -- check` fails for a how-to that shows a setting `Settings` does not hold, and `HowToCardTests` fails for a name there with no card, or a card whose default is not the product's.
- **Source link.**
  A page shows excerpts and never the whole program.
  It ends with a link to the program's file on GitHub, or to its folder when the program has several files, on `main`.
  The Markdown twin at the page's address with `.md` added is written from the same parsed how-to: the same sections in the same order, ending with the same link.
- **Sections.**
  `learn/sections.json` places every how-to in one section, and holds the short tour and the look-alike pairs.
  Its `redirects` map a renamed how-to's old slug to its folder, and the old address keeps a page that sends a browser to the new one, and a Markdown line at the old `.md` address that names it.
- **Search words.**
  `searchWords` in `learn/sections.json` gives every how-to the words a reader types for its task and its title does not hold.
  The first word is the one the how-to is the home of, and it counts most.
  A word goes on a how-to only when its page answers that question: a word that is true of a whole section, or of a task no how-to covers yet, stays out.
- **Asks.**
  `learn/asks.json` is what the question on `/learn` must answer: `first` maps a question to the how-to that must come first (one number, or a list when several are right), `nothing` lists questions that must find no how-to, and `gaps` records tasks no how-to answers yet.
  A new how-to adds its ask, and takes its question out of `gaps`.
  `node --test "tests/LearnSearch/*.test.js"` runs them against the generated `site/learn.html` with the ranking the page loads, `site/assets/learn-search.js`, so the pages are emitted first.

`Acta.Emit -- check` fails for a how-to with no title, no step, no section, no search words, or no `## Remember` list, for a step that is left open, and for a setting shown with no card.

## Tutorials

A tutorial is one program and one long page, generated from `learn/tutorials/<name>/`: a project like a how-to's, in `learn/Learn.slnx` and `learn/runs.json`, beside a `TUTORIAL.md` that opens with `# Title`, a lede, and a byline whose first item is the time it takes, then its `## ` parts, which the page numbers.
What stands between the byline and the first part is shown above the list of parts: put the handler there, so a reader's first screen is the code the tutorial is about.
A run of `> ` lines is a sidebar, for what a reader may do beside the page's main line.
The program carries no SQL: a reader who wants the rows gets the query in a sidebar.
The page never pastes C#: a line `<!-- learn: Party.cs -->` shows that file whole, and `<!-- learn: <step title> -->` shows the lines of that `// learn:` step.
In a listing, a statement that calls the handler's `JobContext` carries the band, with no mark in the source; under the opening stand a link to the program and a line that says what the band and the dotted underline mean.
With `, folded` after the name the code is shown closed, for a reader to open: use it for the file that starts and kills the workers and stands in for outside services, which a reader pastes without studying.
A fenced `output` block and the program's `runs.json` lines each hold the other.
`tutorials` in `learn/sections.json` gives their order and their search words.
`Acta.Emit -- check` fails for a name that is no file or step of the program, a file not shown whole exactly once, code that calls a helper of the repository, a step cut inside a call to the `JobContext`, and an output line or a `runs.json` line the other side does not hold.

A drawing is an `.svg` file in the tutorial's folder, shown once with `<!-- learn: run.svg -->`.
It goes into the page as it is, drawn with the classes of `site/assets/diagrams.css`, so it follows the theme: it opens with `<svg xmlns="http://www.w3.org/2000/svg" class="dg ..." viewBox="..." role="img" aria-label="...">` and carries no style, script, or id.
Its label says in plain words what it shows, and stands in for it in the Markdown twin.
A link shared from a tutorial shows `site/assets/cards/<name>.png`, a picture of 1200 by 630 made by hand, when that file exists, and the site's card when it does not.

## Generated files

Generated files are drift-checked and never hand-edited, and `docs/reference/` holds nothing else: a hand-written page goes in `docs/`.
A stale contract test names its own regeneration command.
The how-to pages are generated too, but git ignores them, so they have no row here ([How-tos](#how-tos)):

| File | Regenerate |
| --- | --- |
| `docs/reference/data-model.md`, `code-families.md`, `schema-{pg,cockroach,mssql,sqlite}.sql` | `dotnet run --project tools/Acta.Emit -- docs` |
| `docs/reference/how-tos.md`, the table of the how-tos | `dotnet run --project tools/Acta.Emit -- docs` |
| Migrations and `src/Acta.SchemaModel/schema-snapshot.json` | `dotnet run --project tools/Acta.Emit -- schema add --name <n>` |
| `src/Acta.SchemaModel/schema-released.json` | `dotnet run --project tools/Acta.Emit -- schema release`, once per release, in the candidate |
| `docs/reference/conformance-contracts.md` | `ACTA_EMIT_DOCS=1 dotnet test tests/Acta.Tests --filter DocsContractTests` |
| `docs/reference/operations.md` | `ACTA_EMIT_DOCS=1 dotnet test tests/Acta.Tests --filter OperationsIndexTests` |
| `docs/reference/openapi.json` and `docs/reference/openapi-3.0.json` | `ACTA_EMIT_OPENAPI=1 dotnet test tests/Acta.Tests --filter OpenApiContractTests` |
| `docs/reference/calendar-definition.schema.json` (mirrored at `site/schemas/calendar-definition-v1.json`) | Hand-maintained JSON Schema, contract-tested against `CalendarDefinition` and OpenAPI by `CalendarDefinitionSchemaTests` |
| `tests/Acta.Tests/Contracts/PublicApiSurface.approved.txt` | `ACTA_EMIT_API=1 dotnet test tests/Acta.Tests --filter PublicApiContractTests` |
| `docs/reference/benchmark.md` and `site/benchmark.html` | `acta-verify publish <run-directory> [--rerun <run-directory>]... --to docs/reference/benchmark.md`; the title and the lines above the verdict are then written by hand, and publishing the record onto itself renders the site page again |
| `site/share/` and the cards of `site/share.html` | `node tools/share-cards/share-cards.mjs`, from the words in `tools/share-cards/cards.json` and the drawings beside them; `--pages` leaves the pictures as they are |
| The persisted-code hash in `PersistedCodeContractTests` | re-pin by hand |

`site/learn/first-project.html` is written by hand, the one page under `site/learn/` git holds.
`TutorialListingTests` compiles its listings against `src/`, so a listing that uses an API the source no longer has fails the fast gate.

`dotnet run --project tools/Acta.Emit -- check` verifies the Emit-owned files.
A regenerated baseline looks like a deliberate one once committed, so read each moved baseline and confirm the move was intended.
From 1.0 the data model is frozen, and from 1.0.2 the HTTP API under `/v1` only grows: a diff that removes a route, a field or a code under `/v1`, or changes what one means, is not made.
The .NET surface is not frozen, but a diff that removes or renames a .NET member is a breaking change, and it waits for a minor release ([freeze policy](./docs/compatibility-and-support.md#freeze-policy)).

### Changing the calendar definition format

Calendar definition version 1 is frozen alongside the data model and `/v1` HTTP contract:

- **Two identical files.**
  `docs/reference/calendar-definition.schema.json` and `site/schemas/calendar-definition-v1.json` must remain byte-identical (`CalendarDefinitionSchemaTests` fails on drift).
- **Additive evolution only in 1.x.**
  Grow v1 only by new `kind` values and new optional members.
  Never alter the canonical stored hash or computed occurrences/windows of an accepted 1.0 definition (`tests/Acta.Tests/Contracts/CalendarDefinitionV1.frozen.json` pins every 1.0 kind).
  A breaking v2 format requires an explicit new root member; `$schema` is an editor aid only and is never a version switch.
- **Closed schema, open OpenAPI responses.**
  Every v1 object in `calendar-definition.schema.json` stays closed (`additionalProperties: false`) so editors and the compiler reject unknown members by path, while OpenAPI schemas reachable from any response leave `additionalProperties` open so 1.0 clients tolerate additive 1.x fields (`OpenApiContractTests.No_schema_reachable_from_a_response_forbids_additional_properties`).
- **Portable Draft 2020-12 subset.**
  Stay inside the keyword allow-list enforced by `CalendarDefinitionSchemaTests` (no `unevaluated*`, no `oneOf`, no `format`, anchored `[0-9]` RE2 patterns with no lookarounds, every `$ref` resolved, and every `$defs` entry used).
- **Verification.**
  After any calendar compiler or schema change, run `CalendarDefinitionSchemaTests` (including the seeded differential harness and frozen 1.0 baseline) and regenerate both `docs/reference/openapi.json` and `docs/reference/openapi-3.0.json` via `ACTA_EMIT_OPENAPI=1`.

## Before opening a PR

The canonical sequence (CI runs these, plus the Playwright smoke and the package smoke `tests/PackageSmoke/run.ps1`):

```bash
dotnet tool restore
dotnet restore Acta.slnx
cd src/Acta.Dashboard/DashboardApp && npm ci && npm test && npm run build && npm run size && cd -
dotnet build Acta.slnx -c Release -p:ActaDashboardSkipNpm=true
docker compose up -d --wait --wait-timeout 300
dotnet test Acta.slnx -c Release --settings tests/Acta.runsettings --filter "FullyQualifiedName!~Acta.Tests.EntityFrameworkCore."
dotnet test tests/Acta.Tests.EntityFrameworkCore -c Release --settings tests/Acta.runsettings
dotnet test learn/Learn.slnx -c Release --settings tests/Acta.runsettings
dotnet csharpier check .
dotnet run --project tools/Acta.Emit -- check
dotnet run --project tools/Acta.Emit -- docs
node --test "tests/LearnSearch/*.test.js"
```

When a change touches PostgreSQL SQL, migrations, or storage retries, also run the local CockroachDB and YugabyteDB conformance suites from [Other PostgreSQL servers](#other-postgresql-servers) (one server or cluster at a time; they run locally rather than in GitHub CI).

Commit history stays linear (no merge commits) and every commit follows Chris Beams' rules: capitalized imperative subject line of at most 50 characters with no trailing period or `feat:`/`fix:` prefix, one blank line, and a body wrapped at 72 characters explaining what changed and why.

**Warnings are errors, and which trees that covers.**
The root `Directory.Build.props` sets `TreatWarningsAsErrors` together with a curated analyzer tier, and `src/`, `tests/`, `anvil/`, `tools/`, `support/` and both `demos/` build under it: the demos chain to the root explicitly, because MSBuild stops at the first `Directory.Build.props` it finds walking up and would otherwise never read it.
A rule that does not apply to a particular tree is switched off in `.editorconfig`, path-scoped, with the reason written beside it; see the `[learn/**/*.cs]` and `[demos/**/*.cs]` blocks for the shape.
Do not add a `[SuppressMessage]` attribute, `#pragma warning disable`, or `unsafe` block to production code: the ruling belongs where the next reader will look for it, not at the site (`SuppressionPolicyTests` enforces this mechanically over `src/`).

These trees are exempt on purpose.
`learn/`, `tests/PackageSmoke/` and `tests/UpgradeProof/` carry their own `Directory.Build.props` that does not chain to the root: how-tos are executable documentation whose shape is dictated by what they teach, and the package smoke and the upgrade proof exist to build the way a real external consumer would, untouched by this repository's build conventions.
Holding any of them to the repo's analyzer tier would defeat the reason it exists.

## Markdown style

Prose in a Markdown file, `site/llms.txt` included, is written one sentence per line.
Markdown joins the lines of a paragraph, so the page reads the same, and a changed sentence is one changed line in a diff.

- A line ends where a sentence ends and nowhere else: there is no width limit, and the editor wraps a long sentence.
- The later sentences of a list item are indented under its first.
- A table row, a heading, a quote and a code block are written as Markdown needs them.
- The shipped sections of `docs/release-notes.md` keep the shape they shipped in, `CLAUDE.md` keeps one line per bullet, the how-to sources under `learn/` keep the lines the emitter reads, and a generated file is whatever its generator writes.

## SQL style

Hand-written SQL (every `*.sql` under `src/Acta/Operations/`; the generated provider `Migrations` and `docs/reference` files are emitter-owned) is maintained in one block style across all three dialects.
No formatter owns it; `SqlStyleTests` enforces the machine-checkable floor (uppercase line-leading keywords, no tabs, no trailing whitespace) and the rest is convention.

An operation's SQL is one piece of behavior written three times: `X.pg.sql`, `X.mssql.sql` and `X.sqlite.sql`, or their `.routine.` forms.
The three are read and changed together:

- Before changing one file, open the other two.
  A defect in one dialect is looked for in the others before it is fixed in the one, and the fix lands in all three in the same commit.
- When a dialect needs no change, its file says why at the place the step would stand, such as `-- SQLite runs one writer, so the read and the write cannot be split.` The reason is then read where the next person looks for the missing step.
- The three files carry the same comments in the same order, word for word where the step is the same.
  A step that only one dialect has carries a comment that gives that dialect's reason.
  A reader who compares two of the files then sees the differences between the dialects and nothing else.
- A comment block spans at most three lines (`SqlCommentPolicyTests`, in each provider's conformance project).
  Where a step carries both, the shared sentences are one block and the dialect's own reason is the next, so the shared block reads the same in every file.

`DialectParityTests` holds the columns an operation returns to the same names and order in every dialect.

The block style, by example:

```sql
SELECT
    j.job_id,
    ns.namespace_name,
    r.job_status_code
FROM {{schema}}.jobs j
INNER JOIN {{schema}}.jobs_state r ON r.job_id = j.job_id
WHERE
    j.job_id = @p_job_id
    AND r.job_status_code = 10 /* JobStatus.Ready */
ORDER BY j.job_id
LIMIT 1;
```

- Clause keywords sit at the statement's indent; nested statements (subqueries, CTE and `IF` bodies, plpgsql blocks) indent by 4.
- `WHERE`/`SET` with a single item stay inline; with two or more, the keyword stands alone and each item gets its own line at +4 (leading `AND`/`OR`).
- Wide `INSERT` column lists and their `VALUES`/`SELECT` projections put one item per line, so the column and value lines pair up one-to-one; a short insert that fits in one line stays inline.
- Multi-line `SELECT` projections put one item per line, except deliberate semantic groupings (the `x, x_override, x_effective` policy triples stay on one line per family); the same latitude covers recurring paired predicates in `WHERE` (the tag owner `entity_code = N AND entity_id = x` idiom).
- SQL Server SQL that compares a column of a temp table, a table variable or a table type with a name or a key declares that column `COLLATE Latin1_General_100_BIN2_UTF8` (exact canonical casing), the collation a `CaseExact` column has: left under the database's own collation, the comparison fails with a collation conflict when the routine is created or run.
- SQL Server SQL holds a key as `nvarchar` wherever it holds one: parameters, variables, temp tables, table variables, table types, and `OPENJSON ... WITH` columns.
  A `varchar` parameter or variable takes the database's code page, which turns every character outside it into `?`, so two different keys would arrive as one.
- Every SQL Server query that update-locks `jobs_state` and joins `jobs` lists `jobs_state` first and carries `OPTION (FORCE ORDER, LOOP JOIN)` so lock order stays `jobs_state -> jobs` under RCSI-OFF too.
- Table models in `src/Acta.SchemaModel/Entities/` group columns by semantic section with trailing audit and concurrency columns (`created_at_utc`, `modified_at_utc`, `version`) at the end (documented exceptions: `EventEntity.created_at_utc` as part of `pk_events`, `JobStateEntity`'s `result*` columns before `version`, and `CalendarEntity`'s key `version`).
- PostgreSQL SQL spells a 32-bit integer `INT4`, never `INTEGER` or `INT`, because other PostgreSQL-compatible databases read those words as another width.
- PostgreSQL SQL creates no temp table and runs no `TRUNCATE` or `ANALYZE`: CockroachDB keeps temp tables behind an experimental setting, and YugabyteDB runs `CREATE TEMP TABLE ... AS` in a DDL transaction of its own, so the locks it takes do not hold.
  A routine carries rows in arrays.
  A statement batch carries a value from one statement to the next in a transaction-local setting, `set_config('acta.<stem>_<name>', <text>, true)` with the file's stem in snake case, rows as JSON read back through `json_to_recordset` and ids as array text.
  Every run of the batch writes the setting before it reads it, because a deploy runs several batches in one transaction and a setting lives to its end.
- A PostgreSQL routine uses no `PERFORM`, `FOUND`, `GET DIAGNOSTICS`, `#variable_conflict` or `FOR` loop over a query, which CockroachDB's PL/pgSQL lacks or refuses, and names no output of a `SELECT ... INTO` or `RETURNING ... INTO` like a parameter, result column or local, because CockroachDB also assigns the output to that variable.
- PostgreSQL SQL that can wait on several row locks sorts the ids inside an array and locks one row a probe, `FROM unnest(ARRAY(SELECT ... ORDER BY 1)) AS k (id) CROSS JOIN LATERAL (SELECT ... WHERE t.id = k.id FOR UPDATE OF t)`, because CockroachDB takes the locks of a sorted subquery or of `ORDER BY ... FOR UPDATE` in another order ([docs/sql-internals.md](./docs/sql-internals.md), "Locks on several rows").
- A writing CTE in PostgreSQL SQL returns a column, `RETURNING 1` where nothing reads it, because CockroachDB refuses one that returns none.
- In a PostgreSQL batch that answers rows, a statement that only takes a lock selects no column, so the session passes over it to the answer, and the relation that takes the lock is aliased `<stem>_lock`, the file's stem in snake case (`start_deployment_lock`), so a spec finds the statement by that name.
- SQL that takes a lock follows the rules and the lock order in [docs/sql-internals.md](./docs/sql-internals.md), "Deadlock prevention": read first and lock after, one command and one short transaction, locks in the listed order, rows of one kind in key order, the row before its index entries.
- A statement that can wait on a row lock decides and answers only from the row it locks and from columns that never change.
  PostgreSQL reads every other row as it stood before the wait, and so does SQL Server with read committed snapshot on for a row its plan read first, so the lock is a statement of its own and the decision is read by the statement after it ([docs/sql-internals.md](./docs/sql-internals.md), "A read after a lock").
  SQLite runs one writer and needs no split.
- A refusal a handler recognizes carries a token before its sentence, the same in every dialect (`ACTA:TAG_CAP:A target may carry at most 32 tags.`), and the handler looks for the token, never for the sentence.
  A guard no handler reads raises a plain sentence.
- Target line length 140, matching `.csharpierrc.json`.

## C# comment style

Every fact has exactly one home, and a comment is the home of last resort.
Deleting a comment that restates code loses nothing - the code still says it.
The homes, in order of preference:

1. **The code.**
   If a name, type, structure change, or assertion can make the fact visible, put it there.
   Self-describing code carries no comments; a comment there is a duplicate, and duplicates rot.
2. **`///` XML docs on declarations.**
   Every comment that sits on a type, interface, method, or property is written as a `///` doc comment.
   Public members get generous docs - contract, behavior, gotchas - written for the IntelliSense reader; that is the product surface.
   Internal members get a tight `<summary>` only (no `<param>`/`<returns>`/`<remarks>` scaffolding unless a tag carries a contract that fits nowhere else), stating only claims the code cannot make.
   A wire DTO, a type whose name `docs/reference/openapi.json` lists as a schema, is the HTTP contract's surface whether public or internal: each member's meaning is written as a property `<summary>` (or a `<param>` line on positional records), which the contract generator writes as the property's description.
3. **A plain `//` comment inside a method body** stating a claim the code cannot make: an invariant, a concurrency or lease contract, an external constraint, a why-not-the-obvious-alternative.
   A few lines at most.
   `//` never sits on a declaration and `///` never appears inside a body, with one structural exception: a comment on one attribute inside an attribute list, or on one parameter inside a positional-record parameter list, stays `//`, because `///` has no valid target there (CS1587).
   On a wire DTO such a note on one member belongs in that member's `<summary>` (or `<param>` on a positional record).
4. **A doc file.**
   Anything needing paragraphs goes to this file or `docs/architecture-decisions.md` (contributors) or `site/llms.txt` (consumers).

Never, anywhere: restating what adjacent code visibly does, section banner comments, naming history, notes addressed to a reviewer, narration of the change being made.

**Voice: plain claim first, then the why.**
The first sentence states the contract or fact in plain words; justification follows.
One fact per sentence.
Do not open with a riddle ("Exact by construction, not by luck:") or argue against alternatives nobody proposed - keep a "rather than Y" only when Y is a real trap someone might reintroduce.
Vivid concrete phrasing is welcome; compressed aphorisms are not.

**Tests:** comments are spec claims.
Keep one-liners stating the contract being proven; delete comments that restate the test name or the arrange block.

`Acta.Tests.Architecture.CommentStyleTests` mechanically enforces the floor across all `src/` projects: plain-ASCII comment text (no em dashes, arrows, emoji), no comment that names a date, a release candidate, a review, or a CI run, no `<remarks>` on internal types (zero exceptions), no stale markers (TODO, "not yet", "placeholder"), no `//` line comments on public/internal/protected declarations (use `///` XML docs), and XML doc blocks of 8 lines or less (wire-DTO `<param>` lines excluded) across the core and SQL providers.
Run that test class after any comment pass.

## C# engineering conventions

- **Prefer `sealed` everywhere.**
  Every concrete (non-`abstract`, non-`static`) class or record in `src/` (public or internal) that has no derived type in `src/` is marked `sealed` (`TypeSealingTests`).
  Design inheritance explicitly; never leave leaf types open by accident.
- **Vertical slices, never horizontal layers.**
  `src/Acta` and `src/Acta.AspNetCore` organize code into vertical operation slices (`Operations/<Group>/<Operation>/`) and named capability folders (`Engine/`, `Domain/`, `Hosting/`, `Http/`), never catch-all horizontal folders (`Services/`, `Repositories/`, `Managers/`, `Helpers/`, `Utils/`, `Common/`).
  `OperationLayoutTests` and `ArchitectureBoundaryTests` hold this boundary.
- **Trailing `CancellationToken ct`.**
  Every non-override, non-framework-interface public method accepting a `CancellationToken` names it `ct` and places it last (`CancellationTokenConventionTests`).
- **Alphabetically sorted `[JsonSerializable]`.**
  Every `JsonSerializerContext` across `src/` and `tools/` keeps its `[JsonSerializable(typeof(...))]` attributes sorted (`StringComparer.OrdinalIgnoreCase`) with zero duplicates (`JsonContextOrderingTests`).
- **Zero local suppressions or `unsafe`.**
  No `[SuppressMessage]`, `#pragma warning disable`, or `unsafe` in `src/` (`SuppressionPolicyTests`; justified `[UnconditionalSuppressMessage]` annotations for Native AOT reflection bridges, such as `JsonJobPayloadSerializer`, stay allowed).

## Naming conventions

The naming rules the public surface is held to, across every contract tier: the .NET surface, the HTTP surface, the SQL schema with its persisted codes, and the telemetry an operator queries.
From 1.0.0 the schema and its persisted codes are frozen, and a name under `/v1` stays as it is.
A name on the .NET surface can still change, and since a rename there breaks a caller, such a change is minimal and waits for a minor release.

A SQL name fits in 63 bytes, because PostgreSQL truncates a longer one without an error (`ProviderMigrationOwnershipTests`).
A constraint or index name is used once in the schema, because SQL Server scopes constraint names and PostgreSQL index names to the schema, not the table (`EntitySchemaTests`).

### Words with one meaning

- **`reasonMessage` is the operator-authored justification on control verbs; `note` is the application-authored annotation** (`ctx.NoteAsync`, the `job.note-recorded` event).
  One word, one meaning: a control endpoint never takes a `note`, a handler API never records a `reasonMessage`.
- **Home is the host a request arrives at, and a line is a ledger that host reaches.**
  A ledger is one database with one permanent name.
  Home's own ledger is the one its top-level `Use{Provider}` selects (`IsHome`); every other ledger it reaches is an `AddLedger` line of its configuration, by its database, by its API's URL, or both.
  A peer is a line reached by its database: the word names mechanics only (`PeerLedgers`, `PeerLedgerCheck`), never a kind of ledger.
  A hub is a host with no ledger of its own: no provider, and lines by API URL alone.
- **`lock` is the object, `lease` is the grant.**
  A lock is the mutual-exclusion thing with an identity; a lease is a time-bounded, renewable ownership grant.
  Lease names mechanics only - columns, TTLs, heartbeats: the execution lease on `jobs_state`, the lease on a lock hold - never a table or a store.
  `ExtendWorkerLeases` "extends the leases" of the executions and lock holds a worker holds; that layering is the rule.
- **`run` is the verb, `execution` is the noun.**
  You run a step here (`RunStepAsync`, `RunWithLockAsync`, `builder.Run`); the ledger records an execution (`ExecutionNumber`, the dashboard's Executions list), with `attempt` as its synonym where it counts against the retry budget (`MaxAttempts`).
  "Run" never appears as a product noun.
  `NextRunAtUtc` stays: it is the verb phrase "next runs at".
  Anvil's certification "run" is internal-tool jargon, out of band.
- **`call` sends a job and waits for its outcome; `enqueue` sends it without waiting.**
  A `JobCall` is either enqueued (`EnqueueAsync`, `ctx.EnqueueChildAsync`) or called (`CallAsync`, `ctx.CallChildAsync`), and a handler's call waits durably.
  A child is a job on any worker with its own retries, so it is called, never run.
- **`pause` stops a runnable thing's progress; `suspend` closes a tenant or a namespace to new work.**
  This is why a job or schedule pauses while a namespace or tenant suspends, and why the outbox relay would pause rather than suspend.
  A job's `suspended` status keeps the word for a second meaning: the job is on a durable wait for a signal or for child jobs.
- **A scheduled definition's one reusable job row is a permanent job** (`JobKind.Permanent`), by that name in everything a user reads: docs, the site, code descriptions, the dashboard, public XML docs, and messages. "slot" never names it there; SQL, internal identifiers, and body comments may keep the word.
  A counted lock's holds are lock slots, or concurrency slots where a `ConcurrencyLimit` sizes them, never a bare "slot"; a `checkpoints` row is a checkpoint, a `steps` row is a step, and executor capacity is counted in executors.
- **An assistant helps a developer write and run code; an agent is software a developer builds with Acta.**
  A heading, a title, a link and a page's first mention say "AI assistant", and the prose after them says "assistant".
  "Coding agent", "AI agent" and a bare "AI" never name the assistant.
  A worker executes jobs, and a workflow coordinates durable execution.
- **`resolve` closes an alert.**
  `ResolveAlert` ends an incident, and no operation outside Alerts starts with `Resolve`; finding a row by its handle is a `Get`.
- **An execution completes; the finalizer writes the completion.**
  `CompleteExecutions` is the operation, `ExecutionCompletion` is what an attempt leaves for it, and `WorkerFinalizer` writes it.
  "Settle" is retired for executions; alert delivery keeps its own settlement vocabulary.
- **`State` is in memory; persisted enums live under `Domain/Codes/`.**
  An enum a running process keeps for itself takes `State` (`InFlightJobState`); one the ledger stores carries `[CodeKind("...")]` (`JobStatus`, `EntityKind`, `EventCode`, mapping columns like `job_status_code`), and the two never share members by accident.
- **A background loop is named for what it does; a channel for what crosses it.**
  A worker's own loops take the `Worker` prefix, as its runtime and context do: `WorkerClaimer`, `WorkerExecutor`, `WorkerFinalizer`, `WorkerHeartbeat` (the established word, kept over an invented noun in -er).
  A loop that serves a system job is named for its job's work (`OutboxRelay`).
  The channels between the worker's loops are `Claimed` and `Completed`.
- **`ledger` is one Acta database**, identified by the one row of `ledgers`.
  It never names the event history, a job's history, or a list of decisions: "event history" names the record of what happened to jobs, the `events` table as a whole, and "events" its rows.

### Identifier suffixes

- **`_ref`** is the uuid behind a public handle: the column stores the uuid, and the API renders it as a prefix plus its 32 hex digits and, for a job, worker or alert on a named ledger (a ledger is one Acta database), `@` and the ledger's name; the column holds the bare uuid either way (`job_ref` is `job_...`, `worker_ref` is `wrk_...`).
  A uuid with no rendered handle is never a `_ref`.
- **`_id`** is a numeric identity, a uuid with no rendered handle, or a standard string identifier kept as its standard writes it (`time_zone_id`, an IANA tz id).
- **`_name`** is a name: Acta's vocabulary, ASCII `dotted.kebab-case`, trimmed and lowercased on input and compared bytewise (`tenant_name`, `rate_name`, `lane_name`, `definition_name`).
- **`_key`** is a key: the caller's identity, any text as a person's name is, trimmed and then kept and compared exactly, with no case folding or normalization; only a control character and an unpaired surrogate are refused (`idempotency_key`, `concurrency_key`, `lock_key`, `correlation_key`, `deduplication_key`).
  Only an idempotency key reserves `sys.`, because the system jobs' keys share its index.
- **`display_name`, `value`, `alert_message`, `failure_message`, `actor`** are display text: any Unicode within a cap, never compared.
- **`_token`** is opaque claim evidence (`claim_token`), proof of ownership rather than identity.

### Composition rules

- **Modifiers append to the complete base name, type marker included.**
  `_override` / `_effective` follow the full column they modify: `job_priority_code_override`, never `job_priority_override_code`.
  Composition outranks type-marker-last for modifiers; constraint-name dedupe handles any `_code` doubling mechanically.
- **Names at typed entry points optimize for brevity; names in inferred positions may carry full qualification.**
  `JobRequestBuilder.Create(...)` is typed at every call site and stays short; `JobEnqueueOptionsBuilder` appears only as an inferred lambda parameter and affords its length.
- **A handler's `JobContext` is named `ctx` and its token `ct`,** in code and in samples.
- **No `Job` prefix on types that are not jobs.**
  The prefix marks the job aggregate's own types and what describes one job (`JobStatus`, `JobContext`, `InFlightJob`); never a type that merely belongs to Acta or acts on many jobs, which a worker's loops do.
- **An `Operations/` group is plural, an `Engine/` box is singular.**
  A group is the aggregate (`Jobs`, `Workers`, `Alerts`); a box is named for its capability (`Worker` holds one worker's runtime, `Alerting` is the process, `Catalog` is what a deployment declares).
  A system job's class is `<Sys>Job` (`OutboxJob`, `RetentionJob`), named for the job, not for what it relays or sweeps.
- **Verb first, plural for a set.**
  An operation, its routine, and a SQL Server table type read as the action they carry, with a plural noun when they act on a set: `ClaimJob` and `ClaimJobs` (routine `claim_jobs`), `CompleteExecutions`.
  A table type is verb first with the plural of the rows it carries and no `_batch` (`complete_executions`, `enqueue_tags`); a type and a routine are different object classes, so they may share a name.
  `Batch` is never the noun.
- **A view column keeps its table column's name; only a decode adds a name.**
  A decoded label is its code column without `_code` (`job_status`; `job_priority_code_effective` decodes as `job_priority_effective`), a decoded payload is `<column>_format` and `<column>_text`, and a joined column that would mislead or collide takes its join path as a prefix (`leased_by_worker_host_name`, `lineage_root_job_ref`).

### Operation names: one name from the route to the SQL

An operation has one name, `Verb` + `Subject` (`PauseJob`, `ListJobs`), and every layer spells it: its folder under `Operations/<Group>/`, its handler, input, response, and rows, its SQL file stem and its installed routine in snake case, the string that scopes its cursor, its method on the group's operations class, its route folder, and its spec.

- **Subject.**
  An aggregate is its own noun (`Job`, `Schedule`, `Calendar`, `Definition`, `Tenant`, `Namespace`, `Worker`, `Alert`, `Tag`, `Outbox`, `Ledger`).
  A part or an attribute of an aggregate carries the aggregate first (`JobStep`, `JobCheckpoint`, `JobSignal`, `ScheduleFiring`, `DefinitionOverrides`), and one subject has one spelling in every operation that names it, the engine's included.
- **`Get` answers one thing, `List` answers items.**
  A `Get` returns its `GetXResponse`, null when nothing is found, and never a collection or a wrapper around one.
  A `List` returns its `ListXResponse`: a page, `IPagedResponse<ListXItem>`, when a facade or a route exposes it, and its rows when only the engine calls it.
- **Verbs are a closed list.**
  An operation starts with a verb listed in `OperationNameTests`, and a new verb is added there on purpose, as a new word in the vocabulary.
  A read is a `Get`, a `List`, a `Count`, an `Explain`, or a `Preview`; a lookup by ref, key, or path is a `Get` (`GetJobIdByRef`, `GetScheduleTarget`); taking rows away is `Remove` (`RemoveTag`), and taking a recorded value off a job is `Clear` (`ClearJobSignal`).
  There is no `Find`, `Match`, or `Delete`.
- **No word repeats the verb, and the public verb wins.**
  `TriggerSchedule`, not `TriggerScheduleNow`; when the stored verb and the public verb differ, the operation takes the public one (`ExplainJob`, `UpdateDefinitionOverrides`).
- **Operations class.**
  The method that runs an operation is `<Operation>Async` when the engine calls it, and the handler it holds is the operation in camelCase.
  A second form of one operation, such as the child enqueue under its parent's fence, takes its own name and is listed in `OperationNameTests` with what differs.
- **Facade.**
  A public method is the operation's name without the facade's noun, plus `Async` on a task: `PauseJob` is `IJobs.PauseAsync`, `ListJobCheckpoints` is `IJobs.ListCheckpointsAsync`.
  `EnqueueJobs` keeps its noun as `IJobs.EnqueueJobsAsync`, because dropping it gives `EnqueueJob`'s method.
  A method that runs several operations, such as `IJobs.WaitAsync`, is named for what it does.
- **Route.**
  A route folder takes its operation's name, and when one operation serves several owners their routes share it (`UpsertTag`), or a folder of one owner's route puts the owner before the subject (`UpsertTenantTag` for `UpsertTag`).
- **OpenAPI id.**
  A route's operation id is its operation's name in camelCase (`pauseJob`).
  When one operation serves routes of several owners, the owner goes before the subject (`listJobTags`, `upsertTenantTag`) and the route with no owner keeps the plain name (`listEvents`); when two routes of one owner serve an operation, the second adds its distinguishing literal path word after the subject (`getJob` and `getJobByIdempotencyKey`).
  The route declares the id where it is mapped, on its `ActaOperationAttribute`, beside the permission the operation needs.
- **Spec.**
  A spec in `tests/Acta.Tests.Conformance/Operations/<Group>/` starts with the operation of the group it proves, `<Operation>Spec` or `<Operation><Facet>Spec` (`GetJobIdByRefSpec`, `EnqueueJobTenantSpec`).
  A spec that proves a rule across the group's operations starts with the group's noun instead, its name or, for a group a facade serves, its singular (`LedgerForwardCodeReadSpec`, `JobIdentifierShapeSpec`).
- **SQL.**
  Every `.sql` file in an operation's folder takes the operation's name as its stem, `<Operation>.<dialect>.sql` or `<Operation>.routine.<dialect>.sql`, so a second statement is a second operation, and the operation loads that statement under its own name.
  One that reads through another operation's statement is listed in `OperationNameTests` with its reason.
- `OperationNameTests` enforces these; `OperationLayoutTests` and `HandlerResponseTests` hold the files and types inside the folder to the name.

### Type names: one suffix per role

A type is `{Subject}{Role}`, one suffix per role.

| Role | Suffix | Example |
|---|---|---|
| Input to a write operation (internal) | `Command` | `PauseJobCommand` |
| Input to a read operation, including public list filters | `Query` | `ListJobsQuery` |
| Executes one command or query | `Handler` | `PauseJobHandler` |
| What an operation returns | `Response` | `PauseJobResponse : IJobControlResponse`, `GetJobResponse` |
| Bound straight from a reader, internal, no public twin | `Row` | `ClaimJobsRow` |
| The column values one batch write binds, internal | `Values` | `JobEnqueueValues` |
| Element of an operation's response | `Item` | `ListJobsItem`, `ListTagsItem` |
| A group's operations class | the group's name plus `Operations` | `JobsOperations : IJobs`, `ExecutionOperations` |
| HTTP request body of a route | `Request` | `PauseJobRequest`, `UpsertTagRequest` |
| Route table of a group / one route | `Endpoints`, `Endpoint` | `JobsEndpoints`, `EnqueueJobEndpoint` |
| Table model, one class per table, named by the table's singular | `Entity` | `JobEntity`, `JobStateEntity` |
| Persisted enum, options, fluent builder, error, attribute | bare domain noun (`EventCode` keeps `Code`), `Options`, `Builder`, `Exception`, `Attribute` | `JobStatus` |
| How a job, an attempt, or a wait ended, for handler code only | `Outcome` | `JobOutcome`, `SignalWaitOutcome` |
| An in-memory registry, built at startup or kept by a running worker | `Registry` | `JobDescriptorRegistry`, `IJobPayloadSerializerRegistry` |

- A response's parts are records of their own, named `<Operation><Part>`.
- A read a caller can reach answers a bounded set: a `List` answers a page, and each collection a `Get`, `Explain`, or `Preview` response holds is capped by a named constant, or is a `List` of its own (`ResponseCollectionTests`).
- Every operation has its own input and response; responses that belong together share an interface, never a class.
- A command's answer is its `XResponse`, its one member named for what it means; a command that answers nothing returns nothing.
- A route reads its own `XRequest`, which the routes serving one operation share, and answers with the SDK's `XResponse`; a route that only renders the payload its operation answers is that operation, under its name, and answers the payload itself as the body; a route that composes several operations is its own operation.
  `EnqueueJobRequest` is the one `Request` outside `Acta.AspNetCore`.
- Every `*Row` carries `[DbProjection]`, lives in its operation's folder, and is never public.
- A type takes the subject of the table it describes (`StepStatus` maps `steps.step_status_code`); `Job` prefixes only what describes a job.
- Banned suffixes: `Result`, `Dto`, `Data`, `Info`, `Model`, `Record`, `ListItem`, `Detail`, `Snapshot`, `Set`, `Store`, `Service`, `Api`, `Page`, `PageRequest`, `Decision`, `HttpRequest`, `HttpResponse`, and `Entity` or `Item` outside their roles.
- `TypeNamingTests`, `HandlerResponseTests`, and `RouteBodyTests` enforce these.

### Public identity: refs and the wire boundary

**A database integer is never a wire identity.**
Surrogate keys are the engine's own bookkeeping: they are guessable, recycled by a restored backup, and meaningless to anyone outside the schema.
Its integer stays behind the boundary; the entity's naming determines its public identity.

**Rule A: refs are for entities without a stable unique name.**
Apply the same rule to every entity:

- **Unnamed entities** use a public ref: Job, Alert, Worker.
  A job's definition name does not uniquely name the job instance.
- **Named entities** use their name or a composed path within the required scope: Definition, Namespace, Tenant, Lane, Schedule, Ledger.
  A schedule uses `namespace/job/schedule-name`.
  A ledger's name is given once and never changes.
  Being a first-class entity does not itself require a ref.
- **Owned entities** use their owner's public identity plus their local name: Checkpoint, Step, Tag.
  They do not need a separate ref.

If an entity gains renames that preserve its identity, introduce a stable public ref as part of that feature; names and paths remain convenient lookups.
A new declaration under a different name follows the normal named-entity rule.
Numeric ids remain internal, subject to the in-process and SQL exceptions below.

Event ids and counters are not caught by this rule - `eventId`, `executionNumber`, `occurrenceCount`, `failureCount`, `version` are *values*, and a value is allowed to be a number, written as a string of digits on the wire when it can pass 2^53, as `eventId` can.

A ref is the prefix plus the UUIDv7's 32 lowercase hex digits, its `N` format: `job_01a14f4e954e7bf68ac609f3fcad8e3d`.
On a named ledger the ref Acta hands out is its address, with `@` and the ledger's name after it.
The bare ref copies with a double-click and searches as one word, and it reads in creation order.
**The prefix is exactly three letters plus an underscore** - `job_`, `alr_`, `wrk_` - so a pasted handle names its own entity and a ref for the wrong one fails to parse rather than resolving.
Parsing takes the prefix exactly and the hex in any casing, then for a job, worker, or alert ref an optional address, `@` and a ledger name as written, and nothing else: no dashed or bare Guid.
Emission is always lowercase.
Refs are minted in C# and passed into the write, never defaulted by the database, so a deduplicated repeat keeps the ref its first firing minted.

A ref that leaves the engine is addressed to the session's ledger, and no ref Acta stores carries an address.
A row's `JobRef`, `WorkerRef`, or `AlertRef` member, read by a generated projection, takes the session's ledger name, so the row resolves with `session.LedgerName`; a `Guid` member stays bare.
A ref is built bare from a Guid only where it is stored or is in no ledger yet, as an outbox row's is.
`RefAddressTests` holds the projection rule and the bare-ref rule, each with its list of the rows and files where bare is right and why, and `NamedLedgerStoresBareRefsSpec` scans every table for an address on a named ledger.

The boundary has three sides, and only two of them are inside it:

- **HTTP/JSON and the CLI are inside.**
  No integer identity appears in a payload, a route, a query parameter, or a printed line, except an event's `entityId`, a string of digits that still names a subject whose row is gone.
  Named entities - definition, namespace, tenant, lane, schedule - use their natural name/path (`{jobNamespace}/{jobName}`, `{tenantName}`, `{jobNamespace}/{jobName}/{scheduleName}`) and carry no ref unless identity-preserving renames require one under Rule A.
- **The in-process .NET API is outside, by documented exception.**
  A handler is already running inside the engine, so making it round-trip a ref would buy nothing and cost a lookup.
  These categories are the whole list, not a pattern to extend:
  - **Read-model id members behind `[JsonIgnore]`.**
    Every public read model keeps its integer id as a property and hides it from JSON, so an in-process caller can pass it straight back into a store or a `List*Query` while the wire never sees it.
    This is the largest category by count and covers the job, event, alert, definition, namespace, tenant, worker, schedule, lineage, and explanation read models alike.
  - **Ambient identity on `JobContext`**: `JobId`, `NamespaceId`, `TenantId`, `WorkerId`.
  - **Addressing and resolution**: `JobLookup.ById`, and `IJobs.GetIdAsync`, which exists precisely to turn a lookup into the internal id an advanced caller then uses.
  - **Write outcomes, failures, and their ids**: `EnqueueJobResponse`, `IJobControlResponse.JobId`, the other `Job*Outcome` records, `JobFailedException.JobId`, `DuplicateIdempotencyKeyInBatchException.ParentJobId` / its `ForChild` factory.
  - **The child-job option** `JobEnqueueOptionsBuilder.ParentJobId(long)`, which takes the parent's id.
  - **The `int`/`long` filter members left on the `List*Query` records**, which the HTTP edge resolves refs into and never binds from the wire; a job or worker filter takes a `JobLookup` or a `WorkerRef` instead.
- **The SQL operator views are outside.**
  `acta.jobs_view`, `acta.events_view`, `acta.workers_view`, `acta.alerts_view` and their peers (`main.acta_*` on SQLite) exist so a DBA can join the schema in a query window; they keep the internal integer columns because joining on them is the point.
  They project the ref columns alongside, so a view can answer both questions, but they are not a wire surface and no gate treats them as one.

### Wire conventions (HTTP/JSON)

- Identities are resource-qualified: `jobRef`, `alertRef`, `workerRef` - never a bare `id`.
- `jobNamespace` is the namespace's name everywhere, on every tier.
- Instants end in `AtUtc` (`createdAtUtc`); every persisted instant is UTC.
- Narrowing booleans end in `Only` and are nullable (`unresolvedOnly`, `liveOnly`).
  A filter on a state with two sides takes the state's name instead: true one side, false the other, null both (`finished`).
- Paging is cursor-only: `pageSize` + opaque `cursor`, `nextCursor`/`hasMore` on the page; no offset paging anywhere.
- **`expectedVersion` is the CAS token on requests; `version` on responses is the new current value.**
  The two never swap names.

### Telemetry: metric instruments

Telemetry is a contract like the other three: a dashboard query binds to an instrument name and an operator's index maps a log field, so both outlive the release that introduced them.

- **Instrument names are lowercase, dot-separated, and `acta.` prefixed** - `acta.executions`, `acta.claims`, `acta.wakeup.publish.failures`.
  The meter itself is `Acta`, because a consumer types it into `AddMeter` as a name; everything under it is lowercase, which is what a metrics backend and its query language read as one namespace.
- **Segments narrow left to right**: subject, then the thing that happened to it (`acta.lock.release.failures`, `acta.alerts.projection.skips`).
- **The unit lives in the instrument, not in the name.**
  `acta.executions.duration` declares `ms` as its unit argument; a name never restates what the unit already carries.
- **Tags stay low-cardinality** - `namespace`, `job_name`, `outcome`, `reason`, `result`, `state`.
  Job id and execution number are deliberately absent from metrics and live on the log scope and traces instead.
  `ActaMetricsTests` pins instrument names, tag keys, and tag values.

### Telemetry: spans

- **The activity source is `Acta`**, as the meter is, because a consumer types it into `AddSource`.
- **A span is named verb, then the name of what it acts on**: `enqueue <job name>`, `execute <job name>`, `step <step name>`.
- **Attributes are lowercase, dot-separated, and `acta.` prefixed, the subject before its property**: `acta.job.ref`, `acta.job.name`, `acta.step.name`, `acta.execution.number`.
  A span attribute may be high-cardinality, which a metric tag may not: every span of one job carries its ref.
- **`acta.outcome` takes the outcome values of `acta.executions`**, so a trace and a metric name an ending by one word.
- `JobTraceSpec` pins span names, kinds, parents, and attributes.

### Telemetry: structured log fields

Every field Acta logs is a mapped field in an operator's index for as long as the index lives.
So a field has one meaning everywhere or it does not exist, it carries the `Acta` prefix so no application field can clash with it in type or meaning, and it has one type: `long` for a number an operator charts, `string` for everything else.

| Field | Type | Why an operator wants it |
|-------|------|--------------------------|
| `ActaJobId` | long | one job's every line of an attempt, across retries, reclaims and workers; on the scope only, since a message names a job by `ActaJobRef` |
| `ActaJobName` | string | every line of one job type |
| `ActaNamespace` | string | everything in one namespace |
| `ActaExecutionNumber` | long | tells one attempt from another |
| `ActaWorkerId` | long | everything the worker that ran an attempt did |
| `ActaCorrelationKey` | string | the caller's business key, joining handler lines to the request that enqueued the job |
| `ActaLedger` | string | everything one ledger did or was asked: every line of an attempt on a named ledger, and a request another ledger could not be sent |
| `ActaAlertRef` | string | one alert's delivery story |
| `ActaAlertKind` | string | what fired, in its wire code (`first-failure`), on the `Acta alert` log-transport line, so log-based alert rules can route |
| `ActaJobRef` | string | the job a line is about, as the dashboard and the API show it: every line of an attempt, and an alert's job |
| `ActaDurationMs` | long | a span in milliseconds (clock skew, a drain) |
| `ActaDetail` | string | the line's human-read value; one shared name, so a one-off value never becomes a new index field |

- src logs only through `ActaLog` (in Acta, also used by Acta.EntityFrameworkCore) and `ActaAspNetCoreLog`, as `[LoggerMessage]` methods: a disabled level costs one check and no formatting.
  `LogVocabularyTests` holds the list above, each method's parameter names and types against it, and bans a log call anywhere else in src.
- `ActaLog.BeginJobScope` stamps `ActaJobId`, `ActaJobRef`, `ActaJobName`, `ActaNamespace`, `ActaExecutionNumber`, `ActaWorkerId`, and `ActaCorrelationKey` on every line of an attempt, the handler's own lines included, and `ActaLedger` beside them on a ledger with a name; `JobLogScopeTests` pins them.
- The success path logs nothing per job.
  Failures, misconfigurations and rare events log, even where the ledger also records them.
  At Debug Acta logs a retried attempt's exception with its stack (the attempt's Warning names the exception's type and message, so an outage downstream warns one short line per attempt).
- A value an operator would not filter or chart by goes into the message text or `ActaDetail`.
  A new field needs the one thing an operator does with it, written in the table.
- A call site that computes an argument (an interpolation, a `ToString`) computes it into a local inside an `IsEnabled` guard; CA1873 fails the build otherwise.
- A string value sits in parentheses in the message (`({ActaDetail})`); a number does not.
- Durations are always milliseconds.

## Source layout

Where code lives in `src/`, and the tests that hold it there.

### Projects

- `src/Acta` is the SDK and the engine, in one namespace, `Acta`: the facade interfaces and the models they return, configuration, the handler API, the operations, the engine, database access, the schema, hosting, and the operator CLI.
  Its public types are the consumer contract, pinned by `PublicApiContractTests`; everything else is internal.
- In `src/Acta`, `AddActa` sits at the project root, with `AddActaHealthChecks` beside it, where a consumer looks for the entry point, as `Use{Provider}`, `MapActaApi`, and `MapActa` do in theirs; `Operations/` holds the operations as vertical slices, `Domain/` what Acta is made of, and `Engine/` runs jobs; the rest sits by capability, in [the other folders](#the-other-folders).
- `src/Acta.Postgres`, `src/Acta.SqlServer`, and `src/Acta.Sqlite` each hold the `Use{Provider}` registration, the `{Provider}Migrations` class, and outbox staging at the project root, the dialect and the migrator (which is also the startup bootstrap) under `Services/`, and its migrations under `Migrations/`, named `M{yyyyMMddHHmmss}_{name}.sql`.
- `src/Acta.AspNetCore` is the HTTP API: `MapActaApi`, the routes in `Operations/<Group>/`, and the `Http/` helpers (route shapes, binding, validation, the JSON context, headers).
  It references only `Acta` (never a provider or dashboard), sharing `Acta`'s internal validation, code-manifest, and payload-depth helpers via `InternalsVisibleTo`.
- `src/Acta.Dashboard` is the dashboard: the Svelte app in `DashboardApp/`, and at the project root `MapActa`, which maps the dashboard and the API in one call, and the code that serves the app.
  It references only `Acta.AspNetCore`, which grants it its internals, and names no type of `Acta`.
- `src/Acta.EntityFrameworkCore` stages jobs on an EF Core context: `UseActa()` and `UseActaOutbox(...)` on the context's options and `Enqueue` on the context at the project root, the save interceptor that writes the jobs, and the outbox it stages into.
  It references `Acta`, uses its public types, `ActaLog`, and for the outbox the request routing and the staging core, and is the one shipped project that references EF Core.
  It names no provider package: the outbox finds the staging type of the one the context's connection needs by name, and that type's initializer adds its insert to the staging core.
- `src/Acta.Testing` is the test host and runners, `src/Acta.Generators` the consumer-shipped source generators, `src/Acta.Generators.Internal` the non-packable repository-internal code, projection, and schema generators, and `src/Acta.SchemaModel` the non-packable persistence entity declarations and `schema-snapshot.json` consumed by code generation, `Acta.Emit`, and tests.
- A file holds one top-level type and is named for it, with the generic arities of one name together and a partial type's other files named `Type.Part.cs`; a type that exactly one other type references, tests aside, sits below that type in its file instead, and a reference from an interface's implementation counts as the interface's, so a type that only an interface and its implementations reference sits below the interface, unless a layout rule gives it a file of its own, or the two files differ in namespace, analyzer rulings, or test allowlist entries.

### Operations

An operation is one thing a caller or the engine can do: pause a job, list alerts, claim jobs.
Each one has a folder, `Operations/<Group>/<Operation>/`, with at most one grouping level above it.
Its one name, `Verb` + `Subject`, is spelled the same in every layer ([operation names](#operation-names-one-name-from-the-route-to-the-sql)).
A group is the aggregate the operations act on (`Jobs`, `Workers`, `Execution`), and its one class, `<Group>Operations`, is how everything outside the group reaches them.
Together this is a vertical-slice tree: a group is a feature, an operation is a slice that holds what it needs, and `Shared/` holds what neighbouring slices share.

One operation:

```text
src/Acta/Operations/Jobs/
  IJobs.cs                           the group's public interface
  JobsOperations.cs                  the group's operations class, one line per operation
  Shared/                            internal helpers several of the group's operations share
  RescheduleJob/
    RescheduleJobCommand.cs          input record
    RescheduleJobHandler.cs          HandleAsync(RescheduleJobCommand) returns RescheduleJobResponse,
                                     and below it RescheduleJobRow, the row its SQL answers
    RescheduleJobResponse.cs         what the facade returns
    RescheduleJob.pg.sql  RescheduleJob.mssql.sql  RescheduleJob.sqlite.sql
tests/Acta.Tests.Conformance/Operations/Jobs/RescheduleJobSpec.cs
```

A read:

```text
src/Acta/Operations/Jobs/GetJob/
  GetJobQuery.cs                     the lookup
  GetJobHandler.cs                   HandleAsync(GetJobQuery) returns GetJobResponse, null when no job matches
  GetJobResponse.cs                  the job
  GetJob.pg.sql  GetJob.mssql.sql  GetJob.sqlite.sql
```

A list:

```text
src/Acta/Operations/Ledger/ListJobs/
  ListJobsQuery.cs                   filters and paging
  ListJobsHandler.cs                 HandleAsync(ListJobsQuery) returns ListJobsResponse
  ListJobsResponse.cs                the page: ListJobsResponse : IPagedResponse<ListJobsItem>
  ListJobsItem.cs                    one job in the page
  ListJobs.pg.sql  ListJobs.mssql.sql  ListJobs.sqlite.sql
```

- A write operation has an `XCommand`, an `XHandler`, and an `XResponse`, public when a facade returns it, or none when it answers nothing.
  A read operation has an `XQuery` (none when it takes no input) and an `XHandler`; a `GetX` returns its `GetXResponse` and a `ListX` its `ListXResponse`.
  The verbs and the suffixes are in [naming conventions](#naming-conventions).
- An operation's public and internal types share its folder: its query, response, and response element (`ListXItem`, `GetXItem`) sit beside its command, handler, and SQL, and a response's parts beside it as `<Operation><Part>` (`ExplainJobWait`).
  Its row (`XRow`) sits below its handler, in the handler's file, when no other file names it, and in a file of its own beside them when one does.
  A type several operations share sits in the `Shared/` folder of the nearest folder holding them all, `Operations/<Group>/Shared/` within a group and `Operations/Shared/` across groups, and only that folder's parent and what lies below it may name it, so it is internal.
  A type that code outside `Operations/` names, or that is public, sits in `Domain/<Group>/`.
  `Acta` has one namespace, so moving a type never changes its name.
- A group's root holds its operations class and the interfaces that class implements, nothing else.
  The class implements the group's public interface when there is one (`JobsOperations : IJobs`), and the engine's extra calls are `internal` methods on it.
  It is hand-written, one line per operation and never `async`: `PauseAsync(...) => pauseJob.HandleAsync(new PauseJobCommand(...), ct)`.
  There is no mediator, no partial class, and no internal interface beside it; the clock's interfaces are the one internal seam, because tests replace the clock.
- A group's handlers and its operations class are registered together in `AddActa`, the class once.
  `IJobs` is the one public interface registered, mapped to the `JobsOperations` instance; it reaches every other group's interface as a property, so those are not registered.
- Code outside `Operations/` calls a group's operations class, or its public interface, and never names a handler or a `Shared/` type.
  Inside, an operation that needs another calls that operation's handler, across groups too, and operations classes never call each other's operations, which keeps the constructor graph free of cycles.
  `JobsOperations` holds the other groups only to hand them out, each acting as its own operator (`ActorOperations.As`).
  A helper that calls a handler is an operation of its own.
- Every operation has its own input and its own response.
  Related responses share an interface; operations share no classes.
- An operation's SQL sits beside its handler under `Operations/`, the schema bootstrap's included, one file per dialect, loaded by the dialect token.
  Inline SQL is `X.pg.sql`, and the dialect's provider assembly embeds it, so a host carries one dialect; a routine is `X.routine.pg.sql`, is not embedded, and reaches a database inside a migration under the installed name `snake_case(stem)`.
  The operator views sit under `Schema/Views/`, also not embedded, and the migrations with each provider, in `Migrations/`.
- Most routes have one of six shapes (paged list, detail, payload, command verb, PUT update, tags) and are one line in the group's `<Group>Endpoints.cs`, in `src/Acta.AspNetCore/Operations/<Group>/`, under the group whose route table maps them even when the SDK operation belongs to another group.
  A route's JSON body is its own `XRequest` in `Operations/<Group>/X/` there, shared by the routes that serve the same operation (`Operations/Tags/UpsertTag/UpsertTagRequest.cs` for the four tag upserts), and it answers with the SDK's `XResponse`, or a payload route with the payload itself as the body.
  A route that fits none of the shapes has its own `XEndpoint.cs` in that folder, and a route that composes what the facades answer is an operation of its own, with its own `XEndpoint.cs`, its `XResponse`, and the response's parts beside it:

```text
src/Acta.AspNetCore/Operations/Jobs/
  JobsEndpoints.cs                   the group's route table, one line per route of a common shape
  PauseJob/
    PauseJobRequest.cs               the route's body; it answers the SDK's PauseJobResponse
  RaiseJobSignal/
    RaiseJobSignalEndpoint.cs        a route of its own shape
  GetJobDetail/
    GetJobDetailEndpoint.cs          the route of an operation the API composes
    GetJobDetailResponse.cs          the job screen it composes
```

- No type under `Operations/` references a type under `Engine/`, except the wakeup publisher in `Engine/Wakeup/`: a write that makes work claimable wakes the claim loop, and that is the one seam through which an operation reaches the engine.
- Specs mirror `src/Acta`: `tests/Acta.Tests.Conformance/Operations/<Group>/` holds the group's specs, each named for the operation it proves or for the group ([operation names](#operation-names-one-name-from-the-route-to-the-sql)); `Engine/<Area>/` holds the engine's; `Schema/` and `Storage/` hold theirs; `Scenarios/` holds the end-to-end specs that run through `ActaTestHost`.
- [`docs/reference/operations.md`](./docs/reference/operations.md), generated by `OperationsIndexTests`, lists every operation in one table per group with the facade method named for it, its routes with each one's OpenAPI operation id, CLI verb, SQL kind (`inline`, `routine`, or spelled per dialect), the tables it writes, and its specs, and under each group the facade methods that compose several operations.

### Engine

`src/Acta/Engine/` is everything between the Store and the handler.
It calls each group through its operations class, never a handler, and it is one folder per box, each named for its capability (singular: `Worker` holds one worker's runtime, `Alerting` is the process; an `Operations/` group is the plural aggregate, `Workers`, `Alerts`):

- `Catalog/`: what a deployment declares, written by a deploy: `CatalogDeployer` runs a deploy of every namespace as one transaction, and `CatalogRegistrar` collects and validates the descriptors, registers the definitions, and reconciles the definition-sourced schedules against each definition's effective policy; contract drift detection and policy, and `SystemJobs` sit below it in its file, and the drift record, the overlay, and the meter check beside it.
- `Worker/`: one worker's runtime: `WorkerRuntime`, its host and startup, `WorkerRuntimeInitializer` (the worker row, clock skew, the stored catalog read into the context, the Stopped stamp), the `WorkerContext` the hot path reads, and the worker's loops with what they share: `WorkerClaimer`, `WorkerExecutor`, `WorkerFinalizer`, `WorkerHeartbeat`, and the `InFlightJobRegistry` that holds each claim from its claim to its written completion.
  `Worker/Context/` is what a handler talks to: `RuntimeJobContext`, the checkpoint slot, and the signals a step throws.
- `Recovery/`, `Retention/`, `Alerting/`, `Outbox/`: the recovery pass the heartbeat runs, and the three system jobs (`sys.retention`, `sys.alerts`, `sys.outbox`) and what they run; `Outbox/` also holds the staging core the provider packages share.
- `Wakeup/`: the wake transport and publisher.
- `Telemetry/`: `ActaMetrics`, the one meter, and `ActaHealthCheck`, the host's health check.

Definitions the boxes rest on: a worker is one process runtime registered for one namespace (a `workers` row, a heartbeat, the right to claim there); an execution is one attempt of a job by one worker (`execution_number`); alerting is `sys.alerts` projecting events into incidents and delivering them; the outbox is staging in the application's transaction plus relay by `sys.outbox`.

### The other folders

- `Domain/`: what Acta is made of.
  Every type outside an operation that is public, or that code outside `Operations/` names, sits in `Domain/<Group>/` for the group it belongs to: refs, lookups, enqueue options and builders, exceptions, each group's control response interface, the claim and completion types, schedule math, the rows the engine reads, and `JobTrace`, the activity source, which the enqueue operations and the worker both name.
  What spans groups, `IControlResponse`, `ControlAction` and `ActaException`, sits at its root.
  `Domain/Codes/` holds the persisted code families with the code attributes and manifests that declare them.
- `Handlers/`: the handler API: `JobContext`, the job attributes, backoff and rate-limit specs, steps, waits, locks, children, and their outcomes.
- `Configuration/`: `JobsOptions`, `SqlProviderOptions`, and the options validator.
- `Payloads/`: `JobPayload`, the payload formats, and the serializers and their registry.
- `Primitives/`: name, key, duration, and ref syntax, the builders `ActaName` and `ActaKey`, text limits, and message truncation.
- `Querying/`: `IPagedResponse`, paging and its cursors, query limits, and query validation.
- `Storage/`: database access beside `Schema/`: the session, `ISqlDialect`, SQL identifier syntax, value coercion, deadlock retry, and the SQL resource catalog.
- `Schema/`: the runtime parameter specs (`ActaSchema`), the migration runner, and the operator view sources in `Schema/Views/`.
  The entity table declarations and `schema-snapshot.json` live in the non-packable `src/Acta.SchemaModel` project.
- `Hosting/`: `ActaBuilder`, the builder interfaces and plug-in seams, provider registration, option validators, and what registration builds and operations read: `WorkerRegistration`, the manifests the process has loaded (`JobManifestRegistry`), a container's `NamespaceOverrides`, the `JobRequestRouting` that builds a `JobRouteRegistry` from them and the container's workers, which the EF Core package's outbox builds too, and `OutboxRelayRegistry`.
  They stay here rather than in `Engine/` because operations name them.
- `Cli/`: the operator CLI, a presenter over the public facades.

### Enforced by

| Test | Rule |
|---|---|
| `OperationLayoutTests` | a group's root holds its operations class and the interfaces it implements, the `Operations/` root no file, and below `Domain/` only `Codes/` and a folder per group; a `Shared/` type, anywhere in `src/`, is internal and named only below the folder's parent; operation folders (`Shared/` is not one) and depth, file names, all three dialects or none, no SQL outside `Operations/`, `Schema/Views/`, and a provider's `Migrations/`, every view in all three dialects, a handler per operation; no `Operations/` file names a type declared under `Engine/` other than `Engine/Wakeup/`; only `Operations/` and registration name a handler, and `Domain/` names no row; route folders in `Acta.AspNetCore` to the same depth and file names |
| `TypeNamingTests` | the banned suffixes, `Request` only in `Acta.AspNetCore` and the SDK's `EnqueueJobRequest`, the `Row` rule, and `Entity` on every table model |
| `HandlerResponseTests` | `XHandler.HandleAsync` takes `XCommand` or `XQuery`, `HandleAsync(XCommand)` returns `XResponse` or nothing, `HandleAsync(ListXQuery)` returns `ListXResponse`, a public one an `IPagedResponse<ListXItem>`, and a `GetX` handler returns `GetXResponse`; rows, commands, queries, responses, and response elements declared in their slice under its name, a row named by no other slice, and every other type in a slice, enums included, starting with the operation's name |
| `ResponseCollectionTests` | every collection on a public or HTTP read response is a page's `Items` or capped by a named constant |
| `OperationNameTests` | an operation and a route folder start with a verb from the closed list, `Resolve` only in Alerts, and every listed verb is in use; a method of an operations class that runs one handler is named for that operation, without the group's noun when public, and holds the handler under the operation's name; every operation a facade runs has a method named for it without the facade's noun; no operation's code spells another operation's name as a string; every `.sql` file in an operation folder takes the folder's name as its stem, and every stem its code loads, through the session, the catalog, or a `StoreCommand`, is its own, spelled as a literal; a route folder is named for its operation, owner-qualified when shared, or holds its own endpoint; a route's OpenAPI operation id is its operation's name in camelCase, owner-qualified when shared, and no two routes share one; a spec in a group's conformance folder starts with one of the group's operations or the group's noun; a `Get` answers one thing and a `List` items; the second forms and the borrowed statement it lists are part of the rule |
| `DuplicateShapeTests` | no two types declaring the same property names, except types of different operations or routes, each owned by the folder that declares it |
| `RouteBodyTests` | a route's body is its own `XRequest`, on no other route but one serving the same operation, and it answers an `XResponse`, the SDK's or its own, or a payload itself; every request and response in `Acta.AspNetCore` sits in the folder named for it |
| `DialectParityTests` | an operation's three SQL files return the same columns |
| `FileLengthTests` | at most 700 lines per source file |
| `LogVocabularyTests` | src logs only through `ActaLog` and `ActaAspNetCoreLog`, whose `[LoggerMessage]` methods take only the log-field vocabulary at its declared types |
| `FileNameTests` | every file in `src/Acta` named for its first top-level type, a partial type's other files `Type.Part.cs` |
| `PublicApiContractTests` | the public types and members of every shipped assembly match `PublicApiSurface.approved.txt` |
| `ArchitectureBoundaryTests` | `Acta.AspNetCore` references only `Acta`, and `Acta.Dashboard` only `Acta.AspNetCore`; EF Core reaches only `Acta.EntityFrameworkCore`, its tests, its how-tos, and `Acta.Tests`, through any project's whole reference closure; no horizontal catch-all folders (`Services`, `Repositories`, `Managers`, `Helpers`, `Utils`, `Common`) in `Acta` or `Acta.AspNetCore` |
| `TypeSealingTests` | every concrete leaf class or record across all shipped assemblies and generators is `sealed` |
| `CancellationTokenConventionTests` | every non-override public method accepting a `CancellationToken` names it `ct` and places it last |
| `JsonContextOrderingTests` | every `JsonSerializerContext` across `src/` and `tools/` sorts `[JsonSerializable]` alphabetically with zero duplicates |
| `SuppressionPolicyTests` | zero `[SuppressMessage]`, zero `#pragma warning disable`, and zero `unsafe` in `src/` |
| `CommentStyleTests` | plain-ASCII comments, no stale markers, no history narration, no `<remarks>` on internal types, and no `//` on declarations across all `src/` projects, plus 8-line XML doc cap on core and SQL providers |
| `DocsReferenceSyncTests` | every `docs/reference/*` file is listed in `CONTRIBUTING.md`, and `docs/operator-guide.md` migration stems match the shipped baseline across all three providers |
| `ExceptionBaseTests` | every exception type a shipped assembly defines, public or not, derives from `ActaException` |

Every rule holds with no known exception: a single violation fails its test.

## Proof harness

Anvil (`anvil/Anvil`) is the local proof harness for crash recovery, retries, worker reclaim, dashboard visibility, and benchmark runs:

```bash
dotnet run --project anvil/Anvil                                        # loopback UI + embedded dashboard at /acta
dotnet run -c Release --project tools/Acta.Verify -- quick --db sqlite # quick benchmark and conformance check
```

Anvil defaults to SQLite for a quick dashboard look.
[Acta Verify](tools/Acta.Verify/README.md) is the headless benchmark and conformance standard: written scenarios run in suites, where `quick` checks a change, `check` runs every scenario briefly, `certify` is what a tag waits for, and `release` is the benchmark round.
Each run writes an evidence bundle under `artifacts/verify/` and never touches tracked documentation.

## Releasing

Publishing is the only automated step: pushing a `v*` tag makes CI pack and, once every job is green, push the packages to nuget.org through Trusted Publishing (the `publish-nuget` job, gated on the `release` environment).
The rest is this checklist.

### The candidate

- Run the checks of this section first, before any long run: `tools/releasing/checklist.sh <folder> <previous-version>` runs them one after another on the candidate, goes on past a step that fails so one run shows every failure, and writes each step's result to `<folder>/exits.txt`.
  Only the dashboard's manual accessibility pass is left to a person.
- Run the sequence in [Before opening a PR](#before-opening-a-pr) in Release.
  Write MSBuild properties as `-p:`, never `/p:`: Git Bash rewrites a leading slash into a path, and the build then compiles nothing and still exits 0.
- The release diff holds no edit to a shipped migration and no destructive statement, renumbered code, reused retired id, or closed-family `255`.
- A patch release asks nothing of an application ([freeze policy](./docs/compatibility-and-support.md#freeze-policy)).
  The approved file sees only signatures, so the rest is read in the diff since the last tag:
  - `PublicApiSurface.approved.txt` gains members and loses none, and none it gains is a required member of an interface an application implements.
  - No property initializer or option default changed.
  - The analyzer release files, `src/Acta.Generators/AnalyzerReleases.*.md`, gain no rule.
  - `Directory.Packages.props` raises no version a shipped package depends on.
  - No CLI output, metric name or log field changed, except where a fix corrects it and the release notes say so.
- The release names its analyzer rules: the rows of `src/Acta.Generators/AnalyzerReleases.Unshipped.md` move under a `## Release <version>` heading in `AnalyzerReleases.Shipped.md`.
- The release records what it ships: run `dotnet run --project tools/Acta.Emit -- schema release`, commit `schema-released.json`, and see `dotnet run --project tools/Acta.Emit -- check --release` pass ([What a release shipped](#what-a-release-shipped)).
- A completion write that keeps failing while the heartbeat renews the lease settles on the same worker once the database returns: `CompleteAndClockChaosSpec`, `WorkerCrashRecoveryChaosSpec`, and `WorkerFinalizerTests`.
- A completion that commits and loses its response is reconciled, not rerun, and never advances a permanent job twice: `CompleteAndClockChaosSpec`.
- Recovery runs while every executor is busy, and one heartbeat takes each due pass: `RecoveryPassSpec`.
- A worker that lost a completion's reply repeats the completion, runs the work enqueued since, and stops clean: Acta Verify's `lost-completion-reply`.
- One admission plan applied twice, by two admitters at once or again after a lost answer, admits its occurrence once, and one planned before a publication retimed its schedule applies nothing: `AdmitScheduleFiringsSpec`, `PublishCalendarSpec`.
- An expiry deployed while a schedule is parked takes effect without a settlement: `RegisterSchedulesPerOccurrenceSpec`, `MisfirePolicySpec`.
- A charged occurrence that is reclaimed, cancelled, restarted, or retired releases and takes its capacity once: `PerOccurrenceSchedulingSpec`, `PerOccurrenceChargeSpec`.
- An operator reads each of these from Acta's own surfaces and has the documented next step:
  - A job whose worker died says its lease expired and that recovery reclaims it: `JobExplainerTests`, `WorkerCrashRecoveryChaosSpec`.
  - A schedule at its capacity reads as waiting for capacity until a settlement wakes it: `ScheduleAdmitterSpec`, `PerOccurrenceSchedulingSpec`.
  - A quarantined outbox row names what refused it, and is requeued or discarded: `OutboxRelayQuarantineSpec`, `ListQuarantinedOutboxSpec`, `RequeueQuarantinedOutboxSpec`, `DiscardQuarantinedOutboxSpec`.
  - A stopped worker leaves one `worker.stopped` event and its unfinished work to recovery: `StopWorkerSpec`, `WorkerFinalizerTests`.
  - Over HTTP each permission passes exactly the routes that name it, a control needs its confirmation header, and a missing credential is challenged: `PermissionTests`, `ControlEndpointTests`, `DashboardAuthorizationTests`.
- Incidents at the failures-only recording level close on the success that answers the failure, and only that one: `FailuresAuditFailureEventSpec`.
- The SQL Server suite passes on the driver major that CI does not run, the newest 7.1 release for as long as Microsoft supports it ([Other dependency versions](#other-dependency-versions)).
- A build refuses a database it cannot run on, and a script-provisioned database runs and re-runs: `MigrationHistoryPreflightTests`, `MigrationHistoryPreflightSpec`, and the `*ProvisionScriptSpec` classes.
- Every runnable how-to shows its task: `dotnet run -c Release --project tools/Acta.Verify -- learn`.
  Keep its `result.md` with the release's evidence.
- The TLA+ models report what they must, when anything under `tests/TlaModels` or a file their action maps name changed since the previous tag: `tests/TlaModels/run-all.sh` ([the models](tests/TlaModels/README.md), "Keeping the models and the engine in step").
- The dashboard's manual accessibility pass is done: keyboard, focus, a screen reader, and zoom, as `src/Acta.Dashboard/DESIGN.md`, "Verification", lists them.
  The smoke suite's scan covers only what a machine can decide.
- The packed packages build as an external consumer would, and their metadata and SBOM are complete: `tests/PackageSmoke/run.ps1`, which CI runs on every pull request, on a push to `main` or `next` and on a tag.
- An upgrade from the previous release holds in both directions: `tests/UpgradeProof/run.ps1 -PreviousVersion <version> -Provider <Sqlite|Postgres|SqlServer>`, once for each provider, with the latest version on nuget.org.
  The packed build applies its migrations and finishes the work the previous release left in flight, and the previous release then starts again on that database: its deploy changes nothing, and it runs one more job.
  On PostgreSQL and SQL Server both are also at work on one database: the migrations are applied while the previous release's worker runs, each build claims jobs the other enqueued, and each worker is killed inside its jobs and the other finishes them.
  The servers are those of `tests/Acta.runsettings`, or of the file `-Settings` names, and the proof drops and creates two databases of its own there.
  Keep its output with the release's evidence, and give its result in the release notes.
  Run it as well before a commit that adds a migration, or that changes what a claim, a completion or a recovery writes.
  Two versions at work on one server database are also run by hand, from the packages [After publishing](#after-publishing) keeps.

### Two commits

- The certified commit, A, is the last commit that touches code, schema, routines, tests, tools, anvil, project files, or a generated artifact.
  Every suite and the certification run against exactly A.
- The tag commit, B, adds only documentation after A: the release notes' evidence paragraph and the release-notes header flip, and the benchmark report when a round is published with the release.
  `A..B` touches only `docs/`, `site/`, and `README.md`.
- A defect found by any of A's runs abandons A: the fix makes a new candidate, and every piece of evidence is re-run against it.
  A fix that touches only `tests/` keeps the evidence, since the certification ran the same binaries: the fix becomes A without a re-run, and the release notes say what it changed.
  A fix under `tests/TlaModels` reruns the models it touches.
  A fix that touches only `tools/Acta.Verify` runs the certification again whole on the fixed commit, which takes under an hour, and the evidence paragraph says what the fix changed.
  A change to a scenario file is a new protocol, and `publish --rerun` merges no run of another protocol into a report: a benchmark round that needs such a fix runs again whole.

### Certification

The tag waits for one [Acta Verify](tools/Acta.Verify/README.md) `certify` run against A, on all three databases, which takes under an hour:

```bash
dotnet run -c Release --project tools/Acta.Verify -- certify --db all --output C:/acta-bench/certify
```

- It runs every correctness and fault scenario and the chaos run, and checks every trial's ledger against the certification checks; the chaos scenario is the certification run under the shipped lease timings.
  It measures no speed: PASS means Acta was correct, and no speed fails a run, so the tag waits for nothing the benchmark round decides.
- The run passes when it exits 0 for the requested scope.
- `--output` names a folder on the drive the earlier runs used, which is C: on the bench machine.
  SQLite's database lives inside the run's folder, so another drive gives SQLite other speeds, and `compare` refuses two runs whose drives differ.
- A run a crash or a cancel stopped resumes when the same command runs again: the databases that finished keep their results, and the report records the resume.
- Run it from a clean worktree of A on an idle box: no builds, other load tests, or disk-heavy work alongside.
  Leave PostgreSQL autovacuum on.
- The run starts its own PostgreSQL and SQL Server containers, one at a time, sized from the Docker VM and tuned for capacity, and records the VM, the limits, and the settings each server reads back in the bundle.
  The Compose servers stay sized for CI and serve the test suites; `--use-compose-servers` runs on them instead, and no release evidence does.
- `dotnet run` gives the managed build, which covers SQL Server; a native publish covers only PostgreSQL and SQLite.
- The release notes' evidence paragraph names the suite and the scope that ran, and any resume.
- It ends with the release record, so a reader can follow a claim back to what ran: the tag commit; the tree the run and the gates ran on, when its commit is not the tag's; each gate with its result and the CI runs; the bundle's run id and the `result.json` line of its `checksums.sha256`; each database server's version, the `version` in the bundle's `histories/*-settings.json`; and that each package's nuspec names the tag commit.
  It carries no machine name, no local path, and no package hash: nuget.org signs a package on arrival, so the bytes it serves are not the bytes that were packed.
- Remove the run's leftovers with `acta-verify cleanup --yes`.

### Benchmark

The benchmark round is the `release` suite, every scenario on all three databases, about five hours, and no tag waits for it:

```bash
dotnet run -c Release --project tools/Acta.Verify -- release --db all --output C:/acta-bench/release
```

- It runs unattended, every night on `main` when the tip has changed: a scheduler starts `tools/releasing/nightly.sh C:/acta-bench/release`, which runs one round for each commit and lets a round that was stopped go on the next night.
  A problem then shows the night it lands, not on release day.
- The disk the databases live on is checked before a round is read, since a QLC drive folded by sustained writes halves the server trials.
- A round's verdict rests on correctness as a certification's does, and also on the storage limit the endurance scenario writes, so a PASS says nothing of speed: the comparison with the previous round does.
- Compare with the previous round from the same machine and drive: `acta-verify compare <previous> <candidate>`.
  Rerun a scenario that reads as a regression on both trees, back to back, twice.
  A gap that survives is fixed, or named in the release notes of the release that ships it.
  Bundles of two measurement versions do not compare, so the first round on a new version sets its rates beside the previous report's by hand.
- Publish the report of a round that passed with `acta-verify publish <run-directory> --to docs/reference/benchmark.md`: in B when the round ran on A or on a commit whose `src/` is A's, and otherwise in a commit of its own.
  Until then the previous report stands, and the release notes name the round they cite and its commit.

### Release notes and docs

- `docs/release-notes.md` has a section for the version, leading with what a consumer must change.
- Flip its header from "Unreleased." to "Tagged <date>." in B, before tagging: the tag captures the header forever.
- Review the README, the guides, and known limitations against the release, including the stability statement.
- Read each sentence on the site that says what the release run checks beside the check it names in `tools/Acta.Verify/Certification/certify.sql`: it claims what the check's comment claims, and carries the blind spot the comment states.
- Set the header of `site/llms.txt` to the release and the date it was verified, and the release details on the front page, `site/index.html`, to the release.
  No other page of the site names a version: the footer links to the releases, and a link to the release notes points at `main`.

### After publishing

- Keep the released packages with the release's evidence: the next release runs this release's worker, built from those packages, against a database its own migrations brought forward, before it ships.
- Create the GitHub release from the tag (`gh release create v<version> --verify-tag`, adding `--prerelease` only for a pre-release), titled with the bare version and carrying the notes' summary, upgrade paragraph, highlights, evidence, and a link to the notes at the tag.
- Clear the NuGet HTTP cache (`dotnet nuget locals http-cache --clear`), bump the Acta versions in `demos/Directory.Packages.props`, build both demos, and run one end to end: the demos consume the published packages.
- Run the start page's primary prompt once, in an empty directory with an AI assistant that sees only the prompt and the published site and packages, and keep the record in the release's evidence folder: client and model, date, the job ref before and after the restart, every hint given, and pass or fail.
  A hint makes it a fail; fix the cause, then run again.
- Once the packages resolve from nuget.org, pack the site with `dotnet run --project tools/Acta.Emit -- site`, which writes the how-to pages and `artifacts/site.zip`, and serve the `site` folder.
  The bundle is what a new deployment of the site is given, never the folder, whose how-to pages are only as new as the last run.
- Read useacta.net by hand before it deploys: the release details on the front page name the released version, the benchmark strip cites the round the release notes cite, the how-to count is current, and every claim still matches the guide.

## Repository layout

```text
docs/       hand-written guides; docs/reference/ holds only generated references (index: docs/README.md)
src/        production packages and source generators
tests/      unit, dashboard, conformance, and provider-specific tests; tests/TlaModels holds the TLA+ models of
            the lease, wait and step protocols
learn/      the how-tos: one small runnable program per task, built by their own learn/Learn.slnx
demos/      larger multi-project apps (production shapes); consume the published Acta packages,
            so they are not in Acta.slnx and build independently of src/
anvil/      Acta Anvil (interactive proof/dashboard harness)
support/    local-hosting helpers shared by how-tos and Anvil (not shipped)
tools/      Acta.Verify (headless evidence suite), Acta.Emit (generated references), releasing (the release
            checklist and the nightly benchmark round)
```

Where to start reading, by area:

| Area | Where to look |
|---|---|
| Public-API design | `src/Acta/Operations/Jobs/IJobs.cs`, domain interfaces, query records (+ XML docs) |
| Durable execution model | [Concepts](./docs/developer-guide.md#concepts-and-glossary), [handler contract](./docs/developer-guide.md#handler-contract) |
| Persistence architecture | `src/Acta/Operations/` (one folder per operation: its public types, handler, and SQL), `src/Acta/{Schema,Storage}/`, the dialect class in each of `src/Acta.{Postgres,SqlServer,Sqlite}/` |
| Provider conformance | `tests/Acta.Tests.Conformance` (specs and test infrastructure); each of `tests/Acta.Tests.Conformance.{Postgres,SqlServer,Sqlite}` compiles the specs against its own `ConformanceFixture` alias, [`docs/reference/conformance-contracts.md`](./docs/reference/conformance-contracts.md) |
| Source generators | `src/Acta.Generators` |
| Dashboard / API | `src/Acta.Dashboard` (`MapActa(...)`), `src/Acta.AspNetCore` (`MapActaApi(...)`) |
| CI, packaging, smoke checks | `.github/workflows/ci.yml`, `tests/PackageSmoke/`, `tests/UpgradeProof/` |

Settled design decisions live in [`docs/architecture-decisions.md`](./docs/architecture-decisions.md).
