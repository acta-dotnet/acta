# Compatibility and support

What is supported, on what, and how fixes ship.

> The latest-version-only rule in [SECURITY.md](../SECURITY.md) governs fixes; this page states the
> support policy in force from 1.0.

## Support matrix

| Target | Tier | Notes |
| --- | --- | --- |
| .NET 10 | Build target | Every package targets `net10.0`, the latest .NET LTS, and no other framework, as a policy choice. The release validation, the benchmark, and the Native AOT publish run on it. |
| .NET 11 | Runs, tested in CI | A `net11.0` application takes the same `net10.0` packages. CI runs the test suites, built for `net10.0`, on the .NET 11 runtime, and builds a `net11.0` application with the .NET 11 SDK that runs a job from the packed packages. The release validation, the benchmark, and Native AOT are .NET 10 only. |
| PostgreSQL 16+ | Production | Server provider; the right default when multiple processes claim work. CI runs the conformance suite on 16, 17, 18 and 19; the release validation and the benchmark run on 18. Majors before 16 are not supported. |
| CockroachDB | Runs via `Acta.Postgres` (conformance + 3-node failover) | Uses `Acta.Postgres` (`UsePostgres`) with automatic server detection and no separate registration. Requires `READ COMMITTED` (`Options=-c default_transaction_isolation=read\ committed`, or database/role default with `sql.txn.read_committed_isolation.enabled = true`); startup and owned sessions refuse `SERIALIZABLE`. Verified locally on v26.4 with the PostgreSQL conformance suite on one node (named-argument `=>` direct-SQL recipes skipped; positional direct-SQL calls tested) and 3-node cluster member-stop failover and cross-node stamp checks per release. Release chaos validation and the published benchmark stay on PostgreSQL, SQL Server, and SQLite. |
| YugabyteDB | Runs via `Acta.Postgres` (conformance + 3-node failover) | Uses `Acta.Postgres` (`UsePostgres`) with automatic server detection and no separate registration. Requires `yb_enable_read_committed_isolation = true` (default in v2025.2+) and `durable_wal_write = true` for durability. Verified locally on v2026.1 with the PostgreSQL conformance suite on one node (transactional DDL rollback, deadlock-counter, and PostgreSQL-only plan/replay specs skipped) and 3-node cluster member-stop failover and cross-node stamp checks per release. Release chaos validation and the published benchmark stay on PostgreSQL, SQL Server, and SQLite. |
| SQL Server 2019+ | Production | Server provider; the right default when multiple processes claim work. The floor comes from `OPTIMIZE_FOR_SEQUENTIAL_KEY`, which the schema uses. |
| SQLite 3.51+ | Production | Single node, one process by design; several processes on one machine work but are discouraged. The floor comes from `jsonb_each`, which batch completion uses; the provider checks the engine version at startup and refuses to start below it, and the engine `Microsoft.Data.Sqlite` bundles clears it. For the concurrency ceiling, see [provider choice](./operator-guide.md#provider-choice) and [known limitations](./known-limitations.md). |
| EF Core 10+ | Optional | `Acta.EntityFrameworkCore` stages a job on a `DbContext`, and the context's `SaveChangesAsync` writes it in the save's transaction, enqueued in the ledger or as an external outbox row. CI runs its tests with EF Core's PostgreSQL, SQL Server, and SQLite providers, at the lowest EF Core 10 the package declares. |
| Native AOT | PostgreSQL and SQLite | Every shipped package but `Acta.Testing`, the reflection-based test host, is marked `IsAotCompatible`, and the PostgreSQL and SQLite providers publish as Native AOT. SQL Server is not a Native AOT target, because `Microsoft.Data.SqlClient` is not, and neither is `Acta.EntityFrameworkCore`, because EF Core is not. |

On PostgreSQL 16 the claim's index scan applies the priority bands as a filter, not an index condition, so the claim-plan test there checks only that the claim locks no more rows than it claims; the plan of the schedule states read is asserted from PostgreSQL 17.

On CockroachDB and YugabyteDB, worker concurrency is sized to the cluster's write capacity, not to the host's processors: the [production checklist](./operator-guide.md#production-checklist) says how.

## .NET support dates

.NET 10 is an LTS release and .NET 11 an STS release; the end of support for both is November 14, 2028.

Dates copied from [the Microsoft .NET support policy](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core) on 2026-11-13; that page is authoritative.

A database driver often moves to its next major with the runtime.
Acta is tested with major 10 of `Npgsql` and `Microsoft.Data.Sqlite` and with majors 6, 7 and 8 of `Microsoft.Data.SqlClient`, and a provider that loads another major says so in one warning at startup: see [coexisting with your application's packages](./operator-guide.md#coexisting-with-your-applications-packages).

## Packages

Published on [nuget.org](https://www.nuget.org/packages?q=Acta):

- `Acta.SqlServer`, `Acta.Postgres`, `Acta.Sqlite`: providers; one reference is enough.
- `Acta`: public API, SDK, and engine; a transitive dependency of the providers.
- `Acta.AspNetCore`: JSON API.
- `Acta.Dashboard`: dashboard; brings `Acta.AspNetCore`.
- `Acta.EntityFrameworkCore`: jobs staged on an EF Core context and written by its save, into the ledger or the external outbox.
- `Acta.Testing`: test host.

Source-generated dispatch (`Acta.Generators`) ships bundled inside these packages; there is no separate reference.
Repository tooling (`Acta.Verify`, `Acta.Emit`) is not published to NuGet.

### Dependency minimums

A package declares a minimum for each dependency, its floor, and no upper bound.
Every floor is a version CI runs the suites on, with no known advisory against it.
A patch release never raises one.
A minor raises one for an advisory or a fix it needs, and its notes say so.
A minor may lower a dependency minimum, which changes what a host that names no version resolves.

## Freeze policy

From 1.0.0 the data model is frozen: the schema, the persisted codes, the stored names, and the stored serialized contracts.
Freezing preserves compatibility and does not prohibit evolution.
A 1.x release changes the data model by an additive migration that keeps a rolling deploy working, so an older build runs against the migrated database, and never by a re-cut baseline.
From 1.0.2 the HTTP API under `/v1` only grows: a release adds routes, fields, query parameters and codes, and neither removes one nor changes what one means; 1.0.2 itself renamed the retention members of a definition.
From 1.0.1 the derivation of a step's idempotency key is frozen as well, because providers hold effects under the keys it gave ([the key's derivation](./developer-guide.md#the-keys-derivation)).

From 1.1.0 a patch release asks nothing of an application that builds and runs on the release before it.
It renames and removes nothing, changes no default, adds no warning that is on by default, raises no dependency floor, and adds no required member to an interface an application implements: a member added there has a default body, so a class that implements the interface still builds and loads, and a call to a member it does not have throws `NotSupportedException`.
1.1.1 makes one exception, early, before applications come to depend on the class: it marks `IdempotencyKey` as obsolete, and 1.2 deletes it ([moving to `ActaKey`](./release-notes.md#moving-from-idempotencykey-to-actakey)).
A fix can change what a defect did, and the release notes name each such change.
A change an application must act on waits for a minor release, whose notes name it first.
A minor may add required members to `IJobs`, so an application that implements, decorates or fakes the interface adds them and rebuilds.
1.0.1 and 1.0.2 came before this rule, and the 1.1.0 section of the [release notes](./release-notes.md#110) says why.

| Change | After 1.0 |
| --- | --- |
| A new table | Allowed |
| A new nullable column | Allowed |
| A new index | Allowed |
| A routine body or a view body | Allowed |
| A new code | Allowed |
| Renaming or dropping a column | Not allowed |
| Changing a column's type or its length | Not allowed |
| Renumbering or reinterpreting a code | Not allowed |
| Changing a stored name's form or meaning | Not allowed |
| Breaking a stored serialized contract | Not allowed |
| Changing how a step's idempotency key is derived | Not allowed, from 1.0.1 |

The repository's own tool refuses the breaks it can read, holding the tree against the newest release tag, and the rest stays with review ([what a release shipped](../CONTRIBUTING.md#what-a-release-shipped)).

An outbox table lives in the producer's database and records no version.
The script that creates it changes nothing where the table exists, and a 1.x release that adds to the table does so with a script of the same kind, which the producer's own migrations run.

A routine body or a view body keeps the parameters, results and meaning the builds that share a database rely on ([provisioning, compatibility, and SQL access](./sql-internals.md#provisioning-compatibility-and-sql-access)), and the forms of stored names are in [architecture decisions](./architecture-decisions.md#storage-and-naming).

## Patch policy

Fixes ship in the next published version of the latest minor only.
There are no backports, no LTS branches, and no hotfix streams.
Acta has one maintainer who owns all of it, so the commitment is best-effort: every issue is read, but no response time and no date for a fix is promised.
Report security problems through [SECURITY.md](../SECURITY.md).

If that maintainer stops, nothing stops with them.
The code is Apache-2.0 and forkable, the packages call no hosted service, and every job, attempt, and schedule is a row in your own database that plain SQL reads without Acta installed.

## Evidence behind the claims

Nearly everything that supports Acta's reliability and performance claims is first-party: it was produced by the project, on the project's machine, and published in this repository.
One measurement is not.

- The test suites: a fast unit gate and a conformance suite run against PostgreSQL, SQL Server, and SQLite in CI on every change, and locally against CockroachDB and YugabyteDB ([CONTRIBUTING.md](../CONTRIBUTING.md)).
- Cluster failover and stamp checks: [Acta Verify](../tools/Acta.Verify/README.md) runs owned 3-node CockroachDB and YugabyteDB member-stop failover (`node-stop`) and cross-node timestamp comparison (`cross-node-stamps`) locally for each release.
- The release validation: chaos runs that kill a worker every five seconds, then reconcile every job with its expected outcome and judge the database's own events, on PostgreSQL, SQL Server, and SQLite; each release's notes record the scale that ran and the verdicts ([release notes](./release-notes.md)).
- The benchmark round: an [Acta Verify](../tools/Acta.Verify/README.md) run on one machine on PostgreSQL, SQL Server, and SQLite, the latest kept in [benchmark.md](./reference/benchmark.md).
- An independent benchmark: on 2026-12-04 and 2026-12-05 the authors of BackWave, another .NET job library, ran .NET job libraries against one PostgreSQL server, on their machine and with their own harness, which is public ([results](https://backwave.app/docs/advanced/benchmark-results/)).
  In that run their audit found that every job of Acta 1.0.0-rc.15 succeeded and that every handler ran once, and Acta's throughput was among the highest measured.
  The run injects no failure, so it says nothing about recovery.
  The page is theirs and can be rerun with other versions and other results, so no figure from it is repeated here.

### What to test first, and where it is already tested

A reviewer's seven first tests, each with the [Acta Verify](../tools/Acta.Verify/README.md) scenarios that run it on every release, on all three databases unless a row says otherwise.
Run one yourself with `dotnet run -c Release --project tools/Acta.Verify -- run <scenario> --db pg|mssql|sqlite`.

| Test | Scenarios | Not covered |
|---|---|---|
| A worker dies after an outside effect and before its step is recorded | `crash-after-effect`, `idempotent-sink-crash`, `non-idempotent-sink`, `at-most-once` | |
| Two workers and one job, with a lease that expires | `pause-beyond-lease`, `kill-busy-worker`, `mass-orphan`, `timeout-late-attempt` | Database latency is not injected; the lease is made to expire by freezing or killing a worker |
| The database goes away during a completion | `database-disconnect`, `database-crash`, `lost-completion-reply` | The first two run on the servers only: SQLite is embedded, with no connection to cut and no process to kill |
| A rolling deployment with changed handlers | `rolling-restart`, `compatible-contract`, `incompatible-contract` | Two builds of one application side by side; the contract scenarios change a fixture's types inside one build |
| A transaction that rolls back | `transactional-enqueue-rollback`, `transactional-enqueue-commit` | |
| A handler that runs long and ignores cancellation | `timeout-late-attempt`, `pause-beyond-lease` | [What such a handler holds until it returns](./known-limitations.md) is a documented limit, not a scenario |
| Retention and database growth | `retention-during-load`, `retained-history`, `retention-live-dependencies`, `schema-upgrade` | Release runs record live and total on-disk database size per trial, but do not run multi-day steady-state bloat soaks; `schema-upgrade` applies an additive migration written for the scenario, not one a release shipped, and work that crosses from one release to the next is [checked](../CONTRIBUTING.md#the-candidate) on all three providers, on PostgreSQL and SQL Server with both releases at work on one database |

There is no third-party audit and no published production case study yet.
If you run Acta in production, an issue describing the workload and what went right or wrong is the most useful contribution the project can receive.
