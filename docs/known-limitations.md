# Known limitations

Known boundaries to review before using Acta in production-like environments.

## Stability status

Acta 1.0.0 is the first stable release.
From 1.0.0 the data model is frozen, the schema and the persisted codes, and the migration history with it: schema changes ship only as additive migrations and the baseline is never re-cut, so a database provisioned by a 1.x build upgrades by migration alone.
The [freeze policy](./compatibility-and-support.md#freeze-policy) says what a 1.x release may and may not change.
From 1.0.2 the HTTP API under `/v1` only grows.
The .NET API is not frozen, but from 1.1.0 a change an application must act on waits for a minor release.

The release candidates re-cut the baseline several times, and 1.0.0 re-cut it one last time.
Storage a candidate provisioned is drained and provisioned again, by the steps in the [release notes](./release-notes.md#100), which drop only what Acta created: no migration translates one baseline into another.
Every baseline statement is existence-guarded, so a later build's re-cut baseline applied over a pre-1.0 database would change nothing and keep, for example, an rc.9 database's 32-bit `jobs_state.execution_number` and its `events` table without the `actor` column this build writes.
Startup and migration apply refuse such a database instead, naming the baseline its history holds.
A history row is a migration name, when it was applied, and the hash of the file when Acta's own runner applied it, never a fingerprint of the schema, so an operator who adapts the applied script keeps the recorded row and carries the difference themselves.

Reprovisioning is a manual step, and it is destructive.

## Execution model

At-least-once execution is not a limit of Acta: it is the guarantee every durable execution engine gives for an effect outside its own storage, since the effect and its record cannot commit together.
What Acta adds is that a step recorded as succeeded does not run again, a step that repeats is handed the key it was first handed, and an at-most-once step refuses to repeat on a retry or after a crash.
A write to the ledger's own database is inside that storage: a [database step](./developer-guide.md#database-steps) commits it with the step's record.

Execution is at-least-once, and a handler re-enters from the top with its completed steps returning their stored results.
That is the model, stated in full under [Execution semantics](./developer-guide.md#execution-semantics); the entries below are the limits inside it.

- **A failing completion write repeats until it lands or the worker stops**, logging Warning, then Error.
  A database outage longer than the lease lets recovery reclaim the job and run it again, finished or not.
  A handler still running through the outage is cancelled 112.5 s, at the default, after the worker sent the last renewal the database answered, and an attempt that ends there is a failed one.
  A failing database stops intake instead of growing memory.
- **A handler that ignores its cancellation token cannot be stopped.**
  It keeps its lease, its concurrency slot, and its locks until it returns, so the job and every job behind those keys wait for it; when it returns normally the job is recorded Succeeded, however late.
  Once it has run more than half a lease past its execution timeout, the worker logs an error naming the job.
  Restarting the worker frees the job: recovery reclaims it and it runs again.
- **SQLite pickup can wait a Windows timer tick.**
  A write that meets another commit holding SQLite's lock waits in SQLite's busy handler, which sleeps in whole milliseconds that Windows rounds up to a 15.6 ms tick, so one job at a time picks up in about 20 ms where the server providers take 3.
- **A worker can claim a job it has no handler for.**
  It hands the job back once and stops claiming that definition for its own lifetime; with no worker carrying it, the job waits Ready until a build with the handler returns or an operator retires the definition, and a backlog of such jobs slows that worker's claims meanwhile.
- **A rate limit caps starts, with its burst on top.**
  Any `T` seconds hold at most `R*T+B` starts, and at most `B` at once, `B` being one second's worth of the rate and at least one.
  A turn more than fifteen minutes late may be swept, so a job that waits that long for a worker, on a meter slower than one per fifteen minutes, waits for a new turn.
  Jobs due at the same moment start in the order they ask, not in the order of their turns.
  In counts: a window of the rate's own period can hold one start more than declared on a meter of one per second or slower (`60/m` up to 61, `100/h` 101, `10/h` 11), and one second's worth of the rate more on a faster one (`600/m` up to 610, `10/s` up to 20 in one second).
  A hard per-second cap needs half of it declared.
- **One rate meter is one row lock**, about a thousand admissions a second cluster-wide.
  A turn under a quarter second away is waited out holding the executor, and a worker that dies in that wait costs the job one attempt.
- **A handler lock stops at the namespace.**
  `RunWithLockAsync` keys are scoped to the job's namespace, as concurrency slots and rate meters are, so two namespaces never serialize on one key.
  Jobs that share one external single-writer resource belong in one namespace.
- **A late write to a table of your own is yours to refuse.**
  Acta refuses its own writes from an attempt that lost its job.
  A handler's write to another table can still land after its lease ran out, under a lock, a lane or a concurrency key too, and replace a newer one: check [`held.FencingToken`](./developer-guide.md#a-late-write-to-a-table-of-your-own) in that write.
  The token is a count the ledger keeps, with no clock in it, so a later holder's number is always larger.
  The count lives in the ledger's database: a number kept outside it, in another database or behind an API, outlives a ledger that is dropped and provisioned again, whose count starts over at 1.
  On SQLite and YugabyteDB the count is a row of the `sequences` table, so there the lock acquires of one ledger take turns.
- **A meter can run at two rates** when a deploy moves a definition onto another meter or a retune races a worker start.
  Workers warn, and one override on any participant fixes it.
- **A provider error at admission bounces the attempt**: it is rescheduled with a message that says so and no reason, spends no budget, and raises no alert; a concurrency slot it took without an answer stays taken for up to one lease.
- **A wait deadline added in a code upgrade arms at the job's next claim**, so a job already suspended under the old code needs a reschedule.
- **A resume runs a job at once when the next run it kept is also the deadline of one of its signal or child waits.**
  The resume takes such a job for one that was paused while it waited, so a handler that rescheduled to that same instant runs once before it.
- **A wait inside a step runs the step's body again up to the wait** on every resume, so what the body does before the wait must be idempotent.
  An at-most-once body cannot wait at all: the call throws.
- **An input update keeps what the job recorded under the old input.**
  The input of a job that is not executing can be updated, and neither the update nor a restart touches a step that succeeded: it returns what it computed from the old input, and signals, variables and children stay as they are.
  A job whose work must run again from the new input is enqueued as a new job, under a new idempotency key with the old job's correlation key ([what each verb does](./operator-guide.md#what-each-verb-does-from-each-status)).
- **A database step covers the ledger's database and nothing else.**
  A call to a provider, or a write to another database, inside its body can still repeat, and is guarded as in an ordinary step.
  Its transaction holds its locks from the body's first read of `step.Transaction` to the commit, so a slow body holds them long.
  On SQLite that is the database's one write lock: every other write waits for the commit, a cancel of the running job among them, so a cancel from outside reaches the body only after it.
  A database step also stands outside the in-process queue that Acta's other writes on SQLite take turns in: it waits for that lock by itself, in no order, so when hundreds of handlers reach a database step in the same second one can take seconds, where an ordinary step's record takes its turn in the queue.
- **A database step whose commit fails ends its attempt without knowing the outcome.**
  The next attempt reads the step's record and either replays it or runs the body again, so the write is never doubled.
  On the last attempt the job fails, and the step's record, where the commit landed, says the write is stored.
- **A lookup narrows the window in which a step's effect repeats; it does not close it.**
  A body that asks the provider for its effect before it acts can still miss it: an attempt whose lease expired can be mid-call when the next one asks, and a provider can answer late.
  An idempotency key the provider deduplicates by, `step.IdempotencyKey` or one from the business operation, is the stronger guard, and an at-most-once step is the one that never repeats on a retry or after a crash.
  An operator's restart runs one again that failed outright.
  The step list computes a step's key when it is read and stores none, so for a step that ran under 1.0.0 it shows the key 1.0.1 makes, not the one the provider was sent ([release notes](./release-notes.md#101)).
- **Compensating on `ctx.IsLastAttempt` is best effort.**
  A worker crash or a lost lease on the last attempt skips the catch block, and a reclaim can spend the budget and fail the job with no handler code running.
  Make the compensation an idempotent step, and run work whose compensation must happen as a child job: the parent compensates when the child lands Failed, since `WaitChildAsync` survives crashes.
- **A descendant walk that stops early leaves the rest of the tree running.**
  It stops when the process walking it dies, or when an operator's cancel hits a database error after its caller stopped waiting.
  Cancelling the job again walks them: `jobs cancel` on the Cancelled job, or **Cancel remaining descendants** on its dashboard page.
  A restart of the job also ends its walk, and the restarted job keeps the descendants the walk had not reached.
- **Every run of a handler after the job's first reads all the job's steps, at its first step call.**
  It keeps their results up to 4 MiB, and a result past that is read when its step is called.
  A job that records steps without end therefore pays more on each run: go on in a new one ([Continuing as a new job](./developer-guide.md#continuing-as-a-new-job)).
- **A permanent job keeps what it adds on each fire.**
  On a definition opting into `ScheduledDelivery.Permanent`, its steps stay as long as the job, which retention keeps while its definition is live, and the direct children it started stay until it has finished and is due, which an `Idle` one never is, so a child or a step named per period is never deleted while it runs.
  Keep the default `ScheduledDelivery.PerOccurrence` for scheduled work whose steps and children should drain with retention ([delivery and capacity](./scheduling.md#delivery-and-capacity)).
- **A wait for a child that finished before a state reset waits for the next recovery pass.**
  `ctx.ResetStateAsync` clears the outcome the job holds of a finished child, and nothing asks the child again: a wait for it afterwards is answered by the next recovery pass, once a lease, and never where the namespace's recovery is switched off.
  A wait with a bound shorter than that reports a timeout for a child that succeeded, so wait for a child before the reset.
- **A child restarted while its parent is mid-attempt costs the parent one retry.**
  A parent that has already read a child's outcome when that child is restarted finds the result cleared and spends one retry before it waits again; restart a child while its parent is parked.
  A bounded wait keeps its deadline through a restart: a child restarted after that deadline has passed is timed out and cancelled when the parent next runs.
- **A permanent job holds only its own direct children.**
  A permanent job never finishes, so it does not keep deeper descendants forever: a grandchild or deeper descendant stays while any non-permanent ancestor above it has not finished or is not yet due, and is removed once those ancestors are due, while the permanent job's direct child stays until the permanent job has finished and is due (which an `Idle` one never is).
  Restarting that child afterwards runs the removed descendant again.
  A job restarted in the moments the sweep is removing its tree, once the ancestors above it are due, likewise finds a removed descendant gone and enqueues it as new work.
  Restart a job in a tree before its ancestors' retention runs out.
- **A scheduled definition declares no lane** (`ACTA0121`), and an opt-in permanent job declares no deadline either, which the deploy refuses.
- **On zone data that gives a zone negative daylight time, an occurrence in a past year is computed by the zone's present rule.**
  Europe/Dublin is the one such zone in force, and Ubuntu 26.04 ships it in that form; Ubuntu 24.04 and Windows do not.
  There Acta computes the zone the ordinary way round from its present rule, and keeps that only while it gives the zone's own clock from the current year on.
  Dublin's rule dates from 1996, so a preview or a backlog that reaches before 1996 can read a local time near a clock change an hour off.
  A schedule from 1996 on fires as it does on any other host.
- **A time-zone rule change misplaces one occurrence of a zoned cron.**
  After a host's time-zone data changes a zone's rules (a tzdata or Windows update), a cron schedule in that zone whose next occurrence was computed under the old rules fires that occurrence at the old instant, an hour off or twice; later occurrences follow the new rules.
  A schedule with a calendar, an availability calendar, or a bound skips such an occurrence as `source-changed` instead ([scheduling](./scheduling.md#catch-up-misfire-and-expiration)).
- **On PostgreSQL, a child enqueued in a REPEATABLE READ or SERIALIZABLE transaction that began before its parent's cancel escapes the cancel.**
  A cancel waits for an open transaction that enqueued a child of the job and cancels that child with its parent, and a child enqueued behind the cancel is refused.
  A transaction that keeps one snapshot for all its statements reads the parent as it was before the cancel, so its child is stored and runs.
  Cancelling the parent again walks it.
- **`OnFinalFailure` and `Info` never alert on a permanent job's ordinary failures**, which return it to `Idle` instead of landing `Failed`.
  Use `OnFailure` on `ScheduledDelivery.Permanent` jobs; default `PerOccurrence` scheduled jobs land `Failed` when their budget is spent, so `OnFinalFailure` and `Info` alert on them as usual.
- **A permanent job whose firing fails for good keeps its automatic alert open at `Failures`** after its next healthy firing, restarted or not: admission resets the failure count that marks a success as a recovery.
  A firing that recovers on a retry within its budget does resolve.
  Otherwise resolve the alert by hand, or run the definition at `Audit`, where every success is recorded.
  One-shot jobs auto-resolve at every level.
- **The alert projector assumes the database clock never steps backwards.**
  After a step, failures stamped below the cursor are missed.
  Repair by setting the `alerts-cursor` variable of the namespace's `sys.alerts` job in `checkpoints` to `{"createdAtUtc":"2027-03-01T08:00:00Z","executionNumber":0,"eventId":0}`, where `createdAtUtc` is an instant before the step, no further back than `JobsOptions.Retention`.
- **On multi-node CockroachDB and YugabyteDB, event timestamps reflect each node's clock and `event_id` does not order across nodes.**
  `created_at_utc` comes from `now()` on the node executing the transaction, and `jobs.job_id` and `events.event_id` sequences cache per node or session (`CACHE 100`), so sequential transitions written through different nodes frequently carry inverted `event_id` values (observed in 40 of 60 cross-node pairs on 3-node CockroachDB under synchronized container clocks, while timestamps remained monotonic and alert order held).
  Keep node clocks tightly synchronized: clock skew wider than the cluster's uncertainty bound can still stamp a later transition on a slower node ahead of an earlier one.
  Events written inside one transaction also list in no fixed id order on these servers.
- **On CockroachDB at `READ COMMITTED`, a `complete_executions` call that waited behind a concurrent deploy, retire, or definition override applies the definition's previous settings (failure policy, retirement status, or alert profile) to that one completion.**
  CockroachDB takes a PL/pgSQL routine's snapshot when the call starts, before the routine acquires its shared schedule advisory lock; the next completion reads the updated definition.
- **A writer that freezes past twice the command timeout** can commit an event the projector already passed, which is then missed (never wrong).
  Keep command timeouts the same across the fleet.
- **A stuck alert projector holds back retention in its namespace.**
  Retention judges a namespace's finished jobs and its events at the earlier of their cutoff and the instant the namespace's `sys.alerts` projector has read to, one instant for the whole namespace.
  A projector that is paused, cancelled, or held at an event it skipped as poison therefore keeps every job and event of its namespace from that instant on, however old, until it moves again; alerts, workers, locks, and lanes are swept as usual.
  Find why the projector stopped: resume `sys.alerts`, or fix the definition whose event it skipped (the `alerts-skip-` variables of the namespace's `sys.alerts` job name the events), or turn that definition's alerts off.
  The next hourly passes then catch up.
- **An outbox row delivered again after its job was purged can become a new job.**
  The relay enqueues a row's job in one transaction and deletes the row in a later one, so a relay that stops between the two delivers the row again.
  That delivery is recognised by the job's ref or its key, and only while the job exists.
  Give the definitions an outbox targets a `Retention` well past any stop of the relay ([Relay behaviour](./developer-guide.md#relay-behaviour)).
- **A requeue command can requeue a row a second time.**
  A relay pass that stalls between planning the command and requeueing its rows, while another pass finishes it and the row is quarantined again, requeues that row once more and records no event for it.
  The row retries as the operator asked; nothing else changes.

## Ordering

- **Claims are ordered, work is not.**
  There is no global FIFO: a claim takes the highest priority and then the earliest due instant, so a retry waiting out its backoff is overtaken by whatever is due sooner.
  A lane is the exception on purpose: its jobs run one at a time in enqueue order, and a failing head holds the lane through its retries ([Lanes](./developer-guide.md#lanes)).
- **Priority is strict, with no aging.**
  A sustained high-priority flood defers the rest; put bulk work in its own namespace.
- **On SQL Server a claim can take a lower priority first.**
  When SQL Server compiles the claim's query for a worker with one free executor, it may read the priority bands in another order than the query writes them, and every claim follows that cached plan until the query is compiled again: jobs of a lower priority are claimed while higher ones are due.
  It needs a database at compatibility level 140 or higher, which is the default from SQL Server 2017, and work due in more than one priority of a namespace.
  No job is lost and none runs twice.
  A Query Store hint pins the written order ([A lower priority runs first on SQL Server](./operator-guide.md#a-lower-priority-runs-first-on-sql-server)).
  PostgreSQL and SQLite are not affected.
- **A `ConcurrencyKey` excludes, it does not order.**
  Waiters are admitted in no order with no bound on the wait, and the exclusion lasts only as long as the lease.
  A waiter that finds the key held is put a few seconds out and is not tried sooner when the holder ends early, so a backlog of short jobs on one key drains slowly; a lane hands over in the transaction that ends its head.
- **Lanes order strictly, at a cost:**
  - a head that retries, waits, or is paused holds its lane, and a poison head holds it until its attempts run out or it is cancelled;
  - a lane advances past a head that failed for good or was cancelled;
  - one job per lane runs at a time;
  - an open transaction that enqueued into a lane holds it until it ends;
  - a laned enqueue inside your transaction needs READ COMMITTED: it is refused under PostgreSQL REPEATABLE READ or SERIALIZABLE and SQL Server SNAPSHOT;
  - a head whose definition no running worker carries stalls its lane;
  - a cycle of waits across lanes is invisible to Acta; give such waits a timeout;
  - a restarted job runs right after the current head, out of its original place;
  - cancelling or recovering a running head can let the next one start while the old handler still runs.
- **Outbox lanes order sequential producers only.**
  Rows staged into a lane in sequence reach the ledger in staging order, but producer transactions open at the same time have no order between them: a row whose transaction commits first can be relayed ahead of an older row still uncommitted.

## Contract evolution

- **The drift guard checks type names and payload formats, not JSON compatibility.**
  Wire compatibility is the application's.
- **The durable-name check sees only the names the build can read.**
  A name built wholly at run time leaves its kind unknown, so the deploy says it could not check it and refuses nothing for it; a name recorded by code that obtains the context through `IJobContextAccessor` or a pipeline behavior is not seen at all ([What a deploy checks](./developer-guide.md#what-a-deploy-checks)).
- **The at-most-once guard check proves only what the build shows.**
  A guard the build could not read is reported and refuses nothing, a forced deploy takes the guard off a step whatever is inside it, and a worker start compares nothing, so a worker of a build without the guard, still running or rolled back to, starts the step as its own build says ([Contract drift](./operator-guide.md#contract-drift)).
- **Retiring a definition cancels its parked jobs but not their descendants.**
- **A recurring firing still running when its definition is retired is cancelled** unless it succeeds or spends its failure budget, which return the permanent job to `Idle` as usual.
  A cancelled permanent job stays cancelled after a deploy reactivates the definition, so restart it.
  While the definition stays retired, retention removes the job once its retention runs out, and the next deploy that declares the definition writes a fresh permanent job.
- **A worker learns of a retire on its next heartbeat**, so a job of the retired definition that starts in that gap still runs once: an attempt that goes back to Ready, or a parked job the retire's passes have not reached yet.
  A job its handler paused stays Paused until it is resumed or cancelled.
- **A job enqueued in the instant its definition is retired can escape the retire's cancel**: the enqueue checked the definition Active before the retire took effect and commits after the passes went by its id.
  It stays parked until the definition is retired again, which cancels it.
- **On SQL Server a retire's pass passes by a parked job another transaction holds as the pass reads it.**
  A Ready one is cancelled by its claim; any other stays as it is until the definition is retired again.
  PostgreSQL waits for the row instead.

## Ledger identity

A ledger is one Acta database, and its name is optional ([ledger identity](./operator-guide.md#ledger-identity)).

- **A running host keeps the ledger it loaded.**
  It reads the `ledgers` row when it starts, after its own deploy commits, and, while its copy has no name, when it is given an address or an `X-Acta-Ledger` name; nothing refreshes it on a timer.
  After another host's deploy names the ledger it prints bare refs until one of those happens, and `GET /capabilities` answers a display name or a description as the host loaded it ([Describe The Ledger](./operator-guide.md#describe-the-ledger)).
- **A host keeps the peer it checked.**
  A peer ledger ([Peer Ledgers](./developer-guide.md#peer-ledgers)) is checked until it first carries its registered name, and after that the host does not read its row again.
- **A service container nobody started hands out bare refs.**
  The ledger loads when the host starts, so code that resolves `IJobs` from a container it never starts gets bare refs on a named ledger until something reads the ledger, such as `jobs.Ledger.GetAsync()`.
  A bare ref passes everywhere, and it equals the job's address, because refs compare by their UUID alone.

## Dashboard and API exposure

Authentication is the host's: Acta ships none.
The surface is local-only by default with controls off, and behind a reverse proxy on the same host `LocalOnly` protects nothing.

- **The dashboard hides only the controls Acta's own permission policies refuse.**
  `permissions` on the capabilities read reflects the four `RequirePermissions` policies, evaluated for that read, and lists all four without them, so a control a host refuses through its own authorization (`ConfigureEndpoints`, a rule that reads the route) still shows and answers 403.

## Storage and providers

SQLite is built for one process: one host that enqueues and runs the jobs on one database file.
Several hosts on one machine can share the file, a worker apart from its producer included, but that is discouraged: they take turns at the file's one write lock, and a wakeup reaches only the process that wrote, so another host picks the work up on its next poll (`SafetyPollInterval`).
Hosts that share the file must also share one process-id space, one operating system rather than containers of their own, because a starting host releases a worker registered under its machine name whose process id it cannot find, and that worker's jobs run again while it may still be running them.
Hosts on several machines, or a file on a network share, whose locking SQLite cannot trust, take SQL Server or PostgreSQL.
A short-lived process beside the host is fine: the control CLI's verbs (`<app> jobs status`, `explain`, `signal`, `cancel`, ...) and a SQL client.
A control verb is one short write transaction the host's writes wait for, and the host sees its effect on its next poll.

On SQLite, Acta's tables share `main` with the application's.
SQLite has no schemas, so the schema is the prefix of every table, index and view Acta creates there (`acta_jobs`, `acta_migrations`), and another schema is another prefix.
The provisioning script creates each table only if it is missing, so an application table that already holds one of those names stays in place, and what follows depends on its columns.
Keep them free in that file.

On SQLite, a `JobId` returned by a transactional enqueue that then rolls back is handed out again.
`sqlite_sequence`, which backs `AUTOINCREMENT`, is an ordinary table, so the counter is rolled back with the transaction that advanced it and the next insert receives the same id.
PostgreSQL and SQL Server allocate from non-transactional sequences, which burn the value instead.
Acta's own contract is the same on all three: a transactional enqueue that rolls back leaves no durable row.
What differs is what the returned identity means afterwards: an application that holds `EnqueueJobResponse.JobId` across a rollback and looks it up later can, on SQLite, read a *different* job that has since been given that id.
Hold `JobRef` instead.
It is a UUIDv7 minted in your process before the row is written, so you have it in advance and nothing else will ever carry it, whereas a `JobId` is only meaningful for an enqueue that committed.

The ids of workers, schedules, tenants, calendars, definitions and namespaces are 32-bit, up to 2,147,483,647.
A worker takes a new one at every start, the only one of the six that process starts use up: 10,000 starts a day last about 590 years, and about 6 on YugabyteDB, where each new connection takes a block of 100 values from a sequence.
Retention deletes old workers, so the low ids are free again by then, and an operator starts the count over: on PostgreSQL and YugabyteDB `ALTER TABLE acta.workers ALTER COLUMN worker_id RESTART WITH 1`, on SQL Server `DBCC CHECKIDENT ('acta.workers', RESEED, 0)`.
Job, event and alert ids are 64-bit.

On SQLite a tenant search ignores case for ASCII letters only, since SQLite's `lower` knows no others: `žaga` does not find `ŽAGA` there, and does on PostgreSQL and SQL Server.

Microsoft.Data.Sqlite (verified in 10.0.16, the version Acta pins) carries an unsynchronized enumeration in `SqliteConnection.Deactivate`: returning a pooled connection walks the custom-function dictionary with no lock, so a concurrent reclaim can fault inside the driver.
Acta avoids triggering this race on its own pooled connections by registering `acta_error` only on the non-pooled persistent writer handle (and on caller-owned connections passed to transactional enqueues, where the caller owns pooling).
Applications that pass pooled `SqliteConnection` instances into Acta's transactional enqueue overloads can still encounter the upstream driver race under heavy concurrent pool churn.

Acta does not depend on snapshot isolation: every mutation is guarded by explicit lock hints or a compare-and-swap predicate, and its SQL is written for `READ COMMITTED`.
On SQL Server it runs and is tested with READ_COMMITTED_SNAPSHOT on and off: no Acta statement waits on an application's open transaction, except the write-write waits RCSI has too (the same lane, parent row, or idempotency key), a lookup of the very job that transaction is still enqueuing, and a statement of that transaction that locks a whole page or table, which no read can skip.
Without RCSI these differ: Explain is not one snapshot, and the read of the `ledgers` row that every deploy, host start and CLI verb makes waits for a transaction that holds the row, such as a hand edit left open, up to the command timeout.
In both modes a dashboard page or count can briefly miss a row another transaction is changing, and a retire can leave a job another transaction holds at that instant unfinished under the retired definition.
Acta turns READ_COMMITTED_SNAPSHOT on only in a database that a start under `MigrateOnStartup` has just created, and leaves the setting as it is everywhere else.
PostgreSQL runs plain `READ COMMITTED` and SQLite runs WAL journal mode; reverting SQLite to a rollback journal reintroduces a global write lock.
An application-imposed `SERIALIZABLE` level on PostgreSQL is untested and refuses laned enqueues.
On **CockroachDB**, **`READ COMMITTED` is required**: CockroachDB ignores `FOR SHARE` row locks under `SERIALIZABLE`, which breaks Acta's execution fences, and refuses laned enqueues.
Acta checks effective `transaction_isolation` once per session on first CockroachDB open and during migration and preflight, refusing `SERIALIZABLE` (an external outbox source on CockroachDB may remain `SERIALIZABLE` because its inline writes open `READ COMMITTED` blocks).
A CockroachDB application that keeps `SERIALIZABLE` on its own business connections may still call non-laned root `IJobs.EnqueueAsync(tx, ...)` inside its own transaction (laned enqueues throw `EnqueueRejectedException` with `Reason = EnqueueRejectionReason.LaneIsolation`; direct SQL sees `ACTA:ENQ_LANE_ISOLATION`); any serialization failure (`40001`) inside a caller-owned transaction reaches the application, because Acta never retries a caller-owned transaction, and direct-SQL child enqueues require `READ COMMITTED`.
On **YugabyteDB**, `yb_enable_read_committed_isolation = true` (default from v2025.2) is required, and `durable_wal_write = true` is required for durability.
Only the supported configurations are exercised by the conformance suites.

SQL provider behavior should be tested under your workload, including claim pressure, long-running handlers, retries, schedule load, alert delivery, retention sweeps, and backup/restore drills.

Large or sensitive payloads should live outside Acta tables.
Store a reference in the job input and keep the body in blob/file/object storage.

## Category boundaries

Acta is not a message bus.
It does not provide a general-purpose transport abstraction, pub/sub fabric, topic model, or Kafka-style streaming.

Acta is not a workflow SaaS.
It does not provide a hosted orchestration control plane, login system, tenant-admin product surface, BPMN, or visual workflow modeling.

Acta is not a streaming platform.
It records durable job lifecycle and operator state; it is not for ordered event streams, consumer groups, retention topics, or replaying high-volume logs.
