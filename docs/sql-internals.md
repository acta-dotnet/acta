# SQL internals

PostgreSQL and SQL Server execute the hot ledger mutations through installed atomic routines and everything else through embedded SQL and installed views; SQLite runs every mutation as embedded SQL inside a transaction the session owns.

This is the execution policy referenced by [the architecture decisions](./architecture-decisions.md).
The server providers each install routines for the hot ledger mutations: enqueue, claim, complete (one batch call for every completion shape), the step writes, checkpoints, leases, meters, job signals and sleep timers, and recovery.
Every other operation, retention, registration, alerts, locks and lock slots, the outbox inbox, and control verbs included, is embedded SQL on every provider.
`SqlCommandCatalogTests` pins the routine list; moving an operation across that line is a decision, because an installed routine is a compatibility obligation and every edit to one is a migration.

## Resources and execution

- Each operation has one file per dialect, addressed by its stem: `Operation.pg.sql` for inline SQL shipped with the binary, or `Operation.routine.pg.sql` for an installed atomic ledger operation on PostgreSQL or SQL Server, whose body reaches a database only inside a migration.
- A command with no embedded file for the dialect runs as the routine of that name; one with a file runs as its text.
  Ledger reads are inline on every provider; SQLite is inline for mutations too.
- A file whose stem ends in `View`, under `Schema/Views/`, is an operator read model, installed by a migration like a routine.
  Views are the operator's read surface: no runtime code reads one.

`SqlResourceCatalog` resolves at most one file for each stem and dialect.
Two files with one stem fail when the catalog is built; a stem with no file is a routine, and `SqlCommandCatalogTests` pins which stems those are, so a typo cannot pass as one.
`DbSession` uses that kind to configure the command.
There is no provider-wide routine switch.

A handler reads through the session's query methods and mutates through its execute methods, and an inline mutation on PostgreSQL or SQL Server runs as one command in one transaction, so it is as atomic as a routine.
A handler never decides transaction ownership from the number of SQL statements.
Parameter binding stays provider-specific, including PostgreSQL arrays and SQL Server TVPs.

A PostgreSQL statement batch keeps no temp table.
A statement hands a value to a later one in a transaction-local setting, rows as JSON and ids as array text, and a lock in a batch that answers rows is a statement that selects no column, so one text runs on PostgreSQL, CockroachDB and YugabyteDB (CONTRIBUTING.md, "SQL style").

**Every mutation operation is atomic.**
The database changes and their audit evidence commit or roll back together.
A higher-level API may orchestrate several operations; this rule does not make those separate calls one transaction.

## Transaction and retry ownership

| Execution path | Atomicity and ownership |
| --- | --- |
| Owned PostgreSQL ledger call | One function invocation, atomic in the database statement transaction. |
| Owned SQL Server ledger call | One procedure invocation; the procedure begins and commits its transaction inside the call. |
| Owned inline mutation | On SQLite `DbSession` starts an immediate transaction, executes and reads the file, then commits. On SQL Server and PostgreSQL the batch is one transaction in the database. On CockroachDB (which keeps a transaction-local setting only in a transaction block) and on YugabyteDB for multi-statement batches (which runs each statement separately inside a block so query-layer retries cover every statement), `DbSession` opens a block around the batch. |
| Caller-transaction enqueue | All three providers join the supplied transaction. Acta never commits, disposes, or retries it. |
| Ordinary read | No additional write transaction. |

A handler's durable calls are each one owned mutation: a step is one, the write that records its success; an at-most-once step, or one asked to store its start, is two, its start and its record; a variable or progress write is one.
A later execution reads the job's steps once, before its first step (`GetJobStepState`), and answers a recorded step from that read with no write; a result the read left out for size is answered by a start that finds the record.
On SQLite each mutation is a write transaction on the process's one write lock.

A single enqueue the process owns is one `enqueue_job` call, and a process keeps a provider-tuned number of them in flight to a ledger at once (6 on PostgreSQL, 3 on SQL Server, 1 on SQLite).
A job that finds all slots busy waits, and the first call to finish hands its place to the job waiting longest, which writes every job waiting behind it, up to 128 in all, as one `enqueue_jobs` call.
A host under load so stores many jobs in one commit, and `enqueue_jobs` shows in its statement statistics without a batch call of its own.
Jobs carrying idempotency keys share a batch as well, except that same-batch colliding keys within one deduplication scope are deferred to a later write so each sees the winner's committed outcome.
A job whose input is over 32 KiB, an enqueue in the caller's transaction, and a child its parent's handler starts always take `enqueue_job`.
A caller that cancels takes a waiting job back unwritten, and a cancel that arrives once a batch holds the job is ignored.
A batch the database refuses stored nothing, and each of its jobs is then enqueued alone, so a refusal reaches only the caller whose job earned it.
Any other failure of a batch reaches every caller in it, and no job in it is written again, because whether the batch was stored is unknown.

A read whose parts must agree has to be one statement.
Under PostgreSQL's read committed, SQL Server's read-committed snapshot (without snapshot isolation), and SQLite's WAL, a statement reads one snapshot and the next statement another, so a batch of SELECTs can pair rows from before a commit with rows from after it.
The explain read returns its header, steps, and checkpoints as one `UNION ALL` for that reason.
The lineage map still reads its nodes and their latches in five statements, so a child can show finished beside a parent latch still pending.

SQL Server procedures use `SET XACT_ABORT ON` and `TRY/CATCH`.
They record `@@TRANCOUNT` at entry, begin and commit only if they own the transaction, and roll back an owned active transaction before rethrowing errors.
An outer transaction remains the owner's responsibility.
SQL Server does not provide independent nested commits: a database error can invalidate or abort the caller's transaction.

Normal server mutations require one operation command, with no separate C# begin/commit calls; an inline write on CockroachDB (and a multi-statement inline write on YugabyteDB) adds the begin and commit of its block.
Do not equate ADO.NET method counts with measured network round trips; driver batching and protocol behavior matter.
SQLite's immediate transaction is an in-process database operation.

The session consumes the intended business result and drains the reader, including trailing errors, before reporting success.
A statement that selects no column, as a batch's lock statement does, answers nothing, and the session passes over it to the business result.
A C# mapping failure cannot promise rollback of an already committed server operation.
SQLite, and a CockroachDB or split YugabyteDB statement batch's block, roll back a mapping failure while the transaction remains uncommitted.

Owned execution retries only confirmed aborted conflicts: PostgreSQL deadlock `40P01`, serialization failure `40001`, YugabyteDB's `XX000` commit-restart refusal (`Commit of transaction that requires restart is not allowed`, where the server rejects the commit without applying it), and PostgreSQL's `0A000` stale auto-prepared plan error (`RevalidateCachedQuery`: `cached plan must not change result type`, raised before executing a `RETURNS TABLE` function whose column list a rolling migration widened; Npgsql evicts the stale statement automatically, so the retry prepares fresh); SQL Server deadlock victim `1205`, `51205` (a refused application lock, a write that lost a new unique key to another writer, or a state reset that found a signal or a child latch it had not locked), and `2801` (an installed routine changed under a concurrent bootstrap); and SQLite busy/locked conflicts after cleanup.
Failed attempts release their resources before another attempt opens.
Binding, mapping, and disposal failures are not database-abort evidence and never trigger replay.
Connection failures or uncertain commit outcomes are not automatically replayed.
SQLite's session-owned commit and final teardown remain outside the retry region.
The commit of a CockroachDB or split YugabyteDB statement batch's block is inside it, as the server's commit of a batch's implicit transaction is: a conflict there aborted the batch, which then runs again.
A caller-owned transaction still gets one attempt, so a serialization failure (`40001`) inside it surfaces to the caller.

Npgsql resets a pooled connection by sending `SET SESSION AUTHORIZATION DEFAULT;RESET ALL;CLOSE ALL;UNLISTEN *;SELECT pg_advisory_unlock_all();DISCARD SEQUENCES;DISCARD TEMP` (`DISCARD ALL` when it holds no prepared statements) ahead of the connection's next command.
An error in that reset reaches the caller as the command's own, while the command behind it still runs and commits.
YugabyteDB answers the seven-statement form with `40001` after a read restart, because it cannot retry a multi-statement query itself, so a retry would run a committed operation again.
Acta's PostgreSQL connections therefore default to `No Reset On Close=true`.
Acta leaves no session state on them, since its settings and advisory locks end with their transaction, and the reset's `DISCARD SEQUENCES` would also drop each session's cached job ids.

On CockroachDB, `DbSession` verifies effective `transaction_isolation = 'read committed'` once on its first opened connection (and PostgreSQL migration and startup preflight check the same), refusing `SERIALIZABLE` because CockroachDB ignores `FOR SHARE` row locks there; PostgreSQL and YugabyteDB skip the probe with zero round trips via startup parameters.
`OutboxSourceDialect` does not enforce it on a CockroachDB outbox source because outbox source writes open explicit `READ COMMITTED` transaction blocks and its reads take no row locks.

## Deadlock prevention

Two transactions deadlock when each holds a lock the other waits for, and the database then aborts one of them.
Acta's SQL is written so that its own transactions cannot form that circle.
The rules are below; the sections under [Explicit exceptions and maintenance](#explicit-exceptions-and-maintenance) hold each rule's cases, named here in quotes.
SQLite runs one writer at a time and cannot deadlock, so the rules bind the PostgreSQL and SQL Server files.

**Read first, lock after.**
What can be found without a lock is found before the first lock is taken.

- A plan is made from plain reads and applied under locks only while what it read still holds.
  An admission plan carries the versions it read, and a version that moved replans ("Schedule lock").
  Retention, reclaim and the lock sweep stage their batch without locks, then lock each row by key and check it again.
- A column that never changes is read without a lock to learn what to lock: `jobs_state.lane_id` names the lane and `jobs.parent_job_id` the parent.
- A lookup through a secondary index answers ids alone, and a second statement locks each row by its primary key ("Alert lock order", "Lane lock order").

**A transaction opens late and ends soon.**
A lock lives until its transaction ends, so a short transaction is a short wait for everyone behind it.

- An operation is one command that begins and commits inside the database ([Transaction and retry ownership](#transaction-and-retry-ownership)).
  Nothing else runs between its begin and its commit: no serializer, no call to another service, no handler code.
- A handler's body runs in no transaction.
  Each durable call is a transaction of its own, and a step's body has ended before the write that records it.
- Work without a bound runs in bounded batches, each a transaction of its own: a retention delete, a reclaim call, a retire's cancel pass, a lane repair pass.
  A row a pass leaves behind is held by no one until the next pass.
- What follows a commit stays out of the transaction: a worker is woken after the commit, and the outbox row of an ingested job is deleted after the enqueue committed.
- Two transactions span commands.
  A deploy's takes its named locks before the rows it writes ("Ledger lock", "Schedule lock").
  A caller's is joined by an enqueue and never owned: the caller decides how long its locks live ([developer guide](./developer-guide.md#direct-transactional-enqueue)).

**Locks are taken in one order.**
A path takes what it needs from this list top to bottom, and a path that holds a later lock does not wait for an earlier one.

1. The ledger lock and the `ledgers` row ("Ledger lock").
2. The namespace name, the schedule locks, then the calendar name ("Schedule lock").
   A lock that covers many rows comes before any of the rows: a path that held a row and waited for the wide lock would deadlock with the wide lock's holder as soon as that holder wanted the row.
3. On PostgreSQL, the claim lock ("Claim lock").
4. `lanes` rows ("Lane lock order").
5. On SQL Server, the named locks of signals and child latches ("Step, checkpoint and rate locks").
6. `jobs_state` rows, and a job's `jobs` row after its state row ("Job lock order").
7. The rows that belong to a job, each after that job's row: its checkpoints and steps ("Execution fence"), its alerts ("Alert lock order").
8. `schedules_state` rows, then `schedules` rows ("Schedule lock").
9. On SQL Server, the event append lock, held for one insert ("Event append lock").

Two paths may take one pair of rows in both orders only when each already holds the same earlier lock, which lets one of them in at a time: a firing's checkpoint and its schedule's state row are taken either way, always under the job's `jobs_state` row.
Where a path cannot keep the order, its section gives the reason the pair is safe, or names the deadlock that is left.

**Rows of one kind are taken in key order.**
Lanes go by `lane_id`, `jobs_state` rows by `job_id`, `schedules_state` rows by `schedule_id`, schedule locks by namespace id, and SQL Server's named locks by name.

- Rows from two sources are sorted as one list.
  A completion batch locks its own rows and the parents its children land on in one `job_id` order: own rows and then parents, each sorted, are two orders.
- On the PostgreSQL servers the ids are sorted inside an array and locked one key probe at a time, because CockroachDB drops the sort of a subquery ("Locks on several rows").

**A row and its index entries are taken in one order.**
SQL Server locks each index key apart from the row, and so does CockroachDB; PostgreSQL has no lock on an index entry.
A statement that seeks an index under a lock and then reaches the row holds the key while it waits for the row, and a statement that moves or deletes the row holds the row and then wants the key.

- The row goes first almost everywhere.
  A walk of a secondary index answers ids without a lock, and the lock or the write then seeks the primary key: a heartbeat that walked `ix_jobs_state_worker_inflight` under locks would hold a key a completion moves while that completion holds the row, so it updates by primary key; the alert paths that start from `ix_alerts_job` or `ux_alerts_ref` lock by `pk_alerts` in a second statement ("Alert lock order").
- A lock taken through a covering index lands on that index's key alone and never meets a lock taken by id, so a lookup of a lane by name answers the id and the lock seeks the clustered key ("Lane lock order").
- Where one path must hold the index key first, every path does: an alert with a deduplication identity is locked through its identity index before the row, by a raise and by every retention delete ("Alert lock order").
- On CockroachDB a write locks the row before it changes or deletes the row's index entry ("A row before its index entries").

**A lock is on a key that exists, never on a gap.**
SQL Server's `HOLDLOCK` and serializable probes lock the range a missing key falls in, which its neighbours share, so writers of unrelated keys wait on each other.
No statement on a table that many transactions extend at once uses them; `HOLDLOCK` is left to operator verbs, on `tenants` and `calendars`.

- A row that may not exist is settled by a point update and then an insert, and the unique index decides a race ("Deduplication race").
- Where two paths must meet before the row exists, each takes a named application lock on the row's own name first ("Step, checkpoint and rate locks").

**A locking statement touches only its own rows.**
A scan under locks takes every row it passes: it waits on other namespaces' open work, and on SQL Server it escalates to the table.

- Every locking read seeks: by hint on SQL Server, by its predicate and key probes on PostgreSQL ("Locking reads seek").
- A set-based write seeks each foreign key it validates ("Foreign keys in set-based writes").
- `jobs` and `jobs_state` take row locks only, so a statement that skips held rows can pass them ("Reads with read-committed snapshot off").

**A path that need not wait does not wait.**
A statement that waits for nothing cannot be part of a circle.

- `READPAST` and `SKIP LOCKED` pass a row another transaction holds, wherever a later pass meets the row again: a claim, a lease renewal, a retention or recovery walk.
- A statement that skips may run against the order.
  The heartbeat renews its lock holds and then its `jobs_state` rows, which a handler's acquire takes the other way round, and it skips the rows.
- A statement that holds nothing while it waits is as safe: `ExtendJobLease` waits for one row in one statement.
- A read that would break the order takes no lock where the answer is still good enough: a timed-out child's cancel reads the awaiting job's row unlocked ("Execution fence").

The order decides who waits.
What the waiter reads once it has the lock is a rule of its own, "A read after a lock".

**The deadlocks that are left are retried.**
A pair that can still deadlock meets in one instant, and its section names it: batches that share idempotency keys ("Deduplication race"), on PostgreSQL a restart of a child against a batch that suspends its parent (under "Explicit exceptions and maintenance"), on SQL Server the completion of an attempt its job has left against a restart or a purge of that job ("Step, checkpoint and rate locks"), a caller's transaction that takes a lane after a row ("Lane lock order"), and CockroachDB's index entries ("A row before its index entries").
The session runs an owned operation again when the database names it the victim, up to `Advanced.DeadlockRetryAttempts` attempts; a caller's transaction gets one attempt and the error ([Transaction and retry ownership](#transaction-and-retry-ownership)).

**The suite holds the rules.**

- The PostgreSQL and SQL Server conformance runs turn the retry off, and `DeadlockCensusSpec` fails a run in which the server's deadlock counter moved.
  A deadlock in the suite is a defect in the lock order, never a test to repeat (CONTRIBUTING.md, "Tests and time").
- `NamespaceIsolationSpec` holds every row of another namespace in an open transaction and names any statement that waits.
- `DialectLeakageAssert` refuses the two sorted-lock forms CockroachDB reorders.
- A staged spec holds one transaction open, proves through `LockWaitProbe` that the other waits on it, and checks the answer after the commit.

A change that adds a lock finds the lock's place in the order first, then reads every path that already takes it for what that path holds before and asks for after.

## Explicit exceptions and maintenance

Acquiring a lock or a concurrency slot in SQL Server's `locks` table must not use `HOLDLOCK` or serializable gap probes.
Acquire uses a conditional point update followed by an insert on a miss; the primary key arbitrates competing inserts.
A duplicate-key loser rolls back its owned transaction and returns not-acquired.
Errors inside a supplied transaction propagate so its owner can roll it back.
Concurrency tests hold the insert stage open to verify that unrelated missing keys can reach it together and same-key races return exactly one token.
`reserve_rate` is the deliberate exception: it takes the meter's application lock exclusive before the row exists ("Step, checkpoint and rate locks") and reads the meter's row and the job's turn row `WITH (UPDLOCK)`, all held to commit, so the expiry sweep's `READPAST` skips them rather than racing them, and the turn the call books is persisted before it admits anything.

External-outbox source commands operate on a producer-owned database, so they remain embedded SQL; Acta installs no ledger routines there.
PostgreSQL executes the claim batch in one implicit transaction; on SQL Server the claim and the finalizes that move a row in its lane each run an ownership-aware transaction block that takes the outbox lock first ("Outbox lock"); SQLite uses an immediate transaction.
Source reads use the query path.
Schema bootstrap and object installation have their separate migration transaction and lock.

Retention is a list of inline operations, each of which deletes one bounded batch: `PurgeExpiredJobs`, `PurgeExpiredEvents`, `PurgeExpiredAlerts`, `PurgeExpiredWorkers`, `PurgeExpiredLocks`, `PurgeUnusedLanes`, and `PurgeOrphanedSchedules`.
`RetentionJob` reads database time once, calculates fixed sweep cutoffs, and runs them in that order.
Jobs and events wait for the alerts projector: each is judged at the earlier of its cutoff and the instant the namespace's projector has read to, the time of the alert floor, so a job goes once its `retention_until_utc` is before that instant and an event once it was created before it.
A namespace with no projector is judged at the cutoff alone.
A delete runs in bounded batches, and an empty batch ends it.
An events pass reads each batch on from the last `(created_at_utc, event_id)` the batch before it examined, so no batch reads again the index entries an earlier one deleted.
The job delete is the exception: a batch its guards keep whole deletes nothing, so it walks the expired range and keeps its place between passes.
Each call reads a batch of its own namespace's expired jobs through `ix_jobs_state_retention`, oldest `retention_until_utc` first, after the cursor the previous pass stored on the slot (`p_after_retention_utc` and `p_after_job_id`, the `retention-cursor` job variable), reading them without update locks and skipping a row another transaction holds.
It then locks each candidate through its `jobs_state` row and then its `jobs` row, re-checks its status and deadline there, and deletes the ones its guards let go.
A full batch answers its last candidate, so the next call reads on past the jobs the guards keep, such as the finished children of a parent that has not finished; a shorter batch reached the end of the expired range and answers no cursor, so the next pass starts at the oldest again and meets the rows it skipped or kept once more.
A pass walks until the range ends, a delete budget's worth of jobs is gone, or its time is spent, and stores its place then, before the later deletes run.
On PostgreSQL the job delete and the lane delete lock their batch in a statement of their own and delete in later statements of the same transaction, so each delete reads what committed before the lock was taken ("A read after a lock"); the other four lock and delete in one statement.
Each batch is atomic; failure or cancellation later in the sweep preserves completed batches.
`RetentionJob` never retries the whole sweep.
Committed undelivered-alert deletions produce one warning per sweep, including when a later batch fails or cancellation stops the sweep.

Every SQL Server statement that updates `jobs_state` through a join carries `WITH (FORCESEEK)`.
The driving set is always a CTE or table variable, which the optimizer estimates at low cardinality; without the hint it may source the update from a clustered scan of `jobs_state`, take an update lock per row, escalate to a table lock once the backlog passes the escalation threshold, and hold it to commit, so every concurrent insert waits out the whole statement.
`pk_jobs_state` is keyed on `job_id` and every such join predicate resolves through it, so a seek is always available and the hint cannot fail to compile.
The claim batch, the single claim, batch completion, and the stuck-job reclaim all take it.

Statements that touch many `jobs_state` rows lock the base row first and never hold an index key while waiting for one.
`CompleteExecutions` changes `job_status_code` and `leased_by_worker_id`, both key columns of `ix_jobs_state_worker_inflight`, so it locks the clustered row and then moves the index key; a worker heartbeat that walked that index instead would hold the key and wait for the row, which is the inversion that deadlocks.
`ExtendWorkerLeases` therefore reads the in-flight ids first and updates through a primary-key seek.

`ExtendWorkerLeases` takes the (job, execution) pairs and the lock holds the process holds, and never waits for a row: it skips one another transaction holds (`READPAST` on SQL Server, `SKIP LOCKED` on PostgreSQL), in its read of the held rows and in its renewal.
It answers each pair with a flag saying whether it was renewed, a pair whose row it skipped among them, and leaves out only a pair whose row it read and found no longer leased by the worker at that execution.
A pair whose row is already deleted is left out too on PostgreSQL and SQLite; SQL Server's `READPAST` cannot tell a deleted row from a held one, so there its attempt stops at the lease deadline rather than the next beat.
A child's completion holds its own `jobs_state` row and its parent's while it waits for the parent's latch, so a renewal that waited on either would hold its worker's heartbeat behind that wait.
The caller cancels an attempt only when its pair is not answered, and moves its lease deadline only when the row was renewed.
The lock holds renew first and without skipping, then the `jobs_state` rows with skipping, so the routine never waits on a `jobs_state` row while it holds a `locks` row.
The answer also carries the namespace's newest `definitions.modified_at_utc`, on which the worker re-reads its policy.

A statement that locks both a job's `jobs_state` row and one of its checkpoints takes the row first on PostgreSQL: the row is always stored, a signal or a latch may not be yet, and PostgreSQL cannot lock a row that is not stored.
`raise_job_signal`, `wait_job_signal`, and `ClearJobSignal` do; `complete_executions` takes each of its rows and then the checkpoint that row awaits, and a child that lands takes its parent's `jobs_state` row before the parent's latch for it.
Taken the other way, a landing that finds no latch and waits for the parent's row deadlocks with the parent's suspension, which holds the latch a wait stored meanwhile and waits for the same row.
SQL Server takes a signal's or a latch's named lock before any row, stored or not ("Step, checkpoint and rate locks"), and under it `complete_executions` reads the checkpoint before the `jobs_state` row.

On both engines a completion batch with a child that can land terminal locks its own `jobs_state` rows and those children's parents in one `job_id` order, before it lands a row; a child that waits or re-arms leaves its parent alone.
Own rows and then parents, each sorted, are two orders: a batch that completes one job and lands a child of a second would deadlock with a batch that completes the second and lands a child of the first.
A restart of a child takes its own `jobs_state` row, then its parent's latch for it, and never the parent's row; on PostgreSQL it can still deadlock with a batch that suspends the parent on that latch and carries a late completion of the child, and the victim's write repeats.
`ResetJobState`, retention's job sweep, and `arm_or_consume_job_sleep_timer` take the job's row before any other row too, the timer as a job-level mutex that two timer names on one job rely on.
A handler's own writes lock the job's row in the orders "Execution fence" gives.

### Foreign keys in set-based writes

SQL Server validates a foreign key inside the inserting statement's own plan, with locking reads even under read-committed snapshot, and chooses the join by the insert's estimated row count.
A batch insert estimated at hundreds of rows validates through a merge join over an ordered scan of the whole parent table, which takes shared page locks; concurrent producers whose uncommitted rows share those parent pages then wait on each other and deadlock.
The driving set is table variables, which the optimizer sizes at their real count whenever the statement compiles after they fill: at a deferred first compile, or at a recompile after a statistic the plan read goes stale.
An unhinted batch write can therefore switch to that scan at any time.
A pinned seek reads more pages than a scan of a small child table, but it locks only the batch's own keys.

- Every `jobs_state` insert in `enqueue_jobs` carries `OPTION (LOOP JOIN)`, so `fk_jobs_state_jobs` seeks each new job by key.
  On the two full-path inserts `fk_jobs_state_lanes` seeks each lane the same way and locks only rows the batch inserted or already holds; the plain fast-path insert leaves `lane_id` `NULL`.
- A deploy's `jobs_state`, `schedules` and `schedules_state` inserts and an admission's roots carry it for the same reason.
- The same rule covers set-based deletes and locking reads driven by a table variable.
  The retention deletes name every permanent table they delete from or read under `UPDLOCK` through their table variables with `WITH (FORCESEEK)`, so the table is always the inner side, sought by key.
  `OPTION (LOOP JOIN)` alone is not enough there.
  Compiled at one row, it keeps nested loops but makes a small permanent table the outer input and scans all of it under update locks.
  The deletes of `jobs` and of `schedules` carry both, since a delete from a table that keys reference checks each key against the table that holds it: a job's `jobs_state`, `alerts` and `schedules` rows, and a schedule's state row, are then sought by the deleted keys.
- The expired-lock sweep is global, so every namespace's retention pass meets the others there.
  Unhinted, its delete scanned all of `ix_locks_reclaim_expired` under update locks.
  Two sweeps then deadlocked on each other's staged rows, and a sweep stalled or rolled back that way left expired rows that concurrent sweeps had skipped under `READPAST`.
  The sweep also held its staged rows' index keys while it waited for their clustered keys, the reverse of every lock writer, and deadlocked against `reserve_rate` moving a meter's expiry.
  It now stages without holding locks.
  Its delete locks each row by clustered key with `READPAST`, skipping one a writer holds, and re-checks the expiry, and on a meter its start state too, since a start can be taken between the stage and the delete.
- Every batch inserts its `jobs` rows by one `MERGE ... ON 1 = 0`, whose `OUTPUT` pairs each row's ordinal with its id, so a lane's positions follow ordinals and no batch orders its ids.
  An unlaned batch runs no lane probe.
  A laned batch marks each idle lane's head before the `jobs_state` insert, reading `ix_jobs_state_lane` once per lane through `WITH (FORCESEEK)`, so that insert reads table variables alone.
- Every lookup of a lane's unfinished members, its head or whether any of them runs, carries `WITH (INDEX (ix_jobs_state_lane), FORCESEEK)`.
  The lane id is a variable and the lookup wants one row, so unhinted the optimizer can walk `pk_jobs_state` from the oldest job until it meets the lane, a cost that grows with every job the table retains.
  Each lookup names `lane_id IS NOT NULL` and a status list inside the index filter, so the hint always compiles.
- A row-at-a-time write, an alert's among them, validates by a seek and needs no hint.
  Updates that leave foreign-key columns alone, and writes to `tags` and `events`, which carry no foreign key, validate nothing.
- PostgreSQL checks each foreign key with a per-row key lookup in a trigger and needs no hint.
  SQLite runs one writer at a time.

### Locking reads seek

On SQL Server a read under `UPDLOCK`, `HOLDLOCK`, or `XLOCK` takes a lock on every row it reads, and so does the read inside a plain `UPDATE` or `DELETE`, which update-locks each row before its filter rejects it; without read-committed snapshot every read shares a lock the same way.
So a scan locks the table a row at a time and escalates, and waits on every other namespace's open work.
A worker serves one namespace and every operation acts on one, so no statement of one may read another namespace's rows: `NamespaceIsolationSpec` holds every row of another namespace in an open transaction, runs each per-namespace operation with a deadline, and names any statement that waits.
Statistics compiled while a table was small price a scan below a seek per row, and a retained table only grows, so every locking read that could scan a permanent table carries `FORCESEEK` (a primary-key equality already seeks), naming the index when the predicate restates a filtered index's filter so the hint always compiles:

- The deduplication probes in `enqueue_job` and `enqueue_jobs` seek `ux_jobs_idempotency_key_root` or `ux_jobs_idempotency_key_child`; the parent lookup seeks `pk_jobs`.
  In `enqueue_jobs` the probe is a join's inner side and names both seek columns: with the index alone the optimizer may seek the leading column and test the key as a residual, reading every key under it once per batch row.
- The same routines look up each job's namespace and definition through `ux_namespaces_name` and `ux_definitions_namespace_name`.
  They run in the caller's transaction, and at repeatable read or serializable every row a read touches stays share-locked until the caller commits, so a lookup that scanned `namespaces` held every namespace's row and deadlocked with deploys writing theirs.
- A map's replay reads its children as `enqueue_jobs` probes, a join's inner side under the list it passes: `ListChildJobsByName` names both columns of `ux_jobs_idempotency_key_child`.
  A typed map then reads its children's results from the executions it passes: `ListJobResults` forces the join order from that list and seeks `jobs_state`, `jobs`, `namespaces` and `definitions` by key.
- The job delete's candidate read seeks `ix_jobs_state_retention` from its cursor and its lock seeks `jobs_state` and `jobs` by key, and the event delete's read seeks `pk_events` on SQL Server and PostgreSQL (`(namespace_id, created_at_utc, event_id)`) and `ix_events_namespace_created` on SQLite from its pass's position, and deletes each event by its key.
- The outbox claim, its lease recovery and lane check, the relay's finalizes, the backlog count, and the operator's quarantine reads, requeue, and discard seek without naming an index, because the producer owns that table's DDL.
  A scan of the producer's table would also wait on every row a producer transaction still holds uncommitted.
- A completion's and a registration's updates of `schedules` and `schedules_state` seek by key.
  Fires in one namespace share its schedule lock and registrations in different namespaces run at once, so an update that scanned would wait on rows another holds, and two such scans deadlock on each other.
- A deploy reads and writes `definitions` through `ux_definitions_namespace_name`: `RegisterDefinitions` in its update and its reads, the contracts read after it, and the schedule-state read, which seeks each definition's schedules, their states, and their permanent jobs' `jobs_state` rows by key from there, since `schedules` has no namespace index.
  A deploy holds the rows it writes until it commits and serializes only with deploys of its own namespace, so a statement that scanned would lock, or with `READ_COMMITTED_SNAPSHOT` off wait on, every namespace's rows; concurrent deploys of different namespaces deadlocked that way.
- Every other read of one namespace's schedules seeks that namespace's rows too: an admission pass's read seeks its due schedules through `ix_schedules_state_due` and each member of their permanent jobs through `ix_schedules_job`, the horizon read it makes between passes seeks the same index and each row behind it by key, its apply reads the jobs and roots its evidence names by key, and a namespace calendar's plan read, a publication's check for a schedule its plan missed, and an archive's count of the family's schedules start from the namespace's definitions.
  A draft's name check seeks the sys namespace's family.
  A shared family's schedules span every namespace, which no index reaches: its publication and archive hold the sys schedule lock every deploy takes shared, and its plan read skips a row another transaction holds.
- A handler's resolve by key finds its open incident through `ux_alerts_deduplication_key` (`GetAlertRefByDeduplicationKey`).
  The read takes no lock of its own, but a plan compiled while `alerts` was small scanned `pk_alerts`: with `READ_COMMITTED_SNAPSHOT` off it waited on every namespace's held rows, and with it on it read every alert the table retains on each call.
- The dashboard's reads look up other jobs by key from the rows they list: a row's parent and lineage root in the jobs list and the events list, those and the head of its lane on a job's page, and a latch's child in `ExplainJob`.
  A primary-key equality on a parameter seeks, and a join by key does not until it is told to: while `jobs` is small such a join scans it, and with `READ_COMMITTED_SNAPSHOT` off the scan waits on an application's uncommitted enqueue.
  The events list reads a job's children for its timeline and skips one another transaction holds.
- A forced seek compiles only when every call has a seek predicate, so a read whose namespace filter is optional seeks through a join from the namespace and compiles per call (`ListDefinitions`), or reads one range of namespace ids, the named one or every one (`ListCalendars`).
  A list of values on the leading column names that column alone.

The claim and the completion read `jobs` and `jobs_state` without locks, through joins from a table variable, and pin those joins with `FORCESEEK` too: the same stale estimate turns them into a scan whose cost grows with every job the table retains.

On PostgreSQL the predicate does the pinning.
`complete_executions` locks its batch's `jobs_state` rows, and `extend_worker_leases` reads and locks the held ones, by `pk_jobs_state` probes, with the worker test written `leased_by_worker_id IS NOT DISTINCT FROM p_leased_by_worker_id`.
Written `=`, the test implies the filter of the partial `ix_jobs_state_worker_inflight`, and a cached generic plan may walk the worker's whole range of that index instead.
That range holds a dead entry for every attempt the worker finished until vacuum removes it, so the walk grows between vacuums, and which plan runs depends on the statistics autoanalyze last took.
No index serves `IS NOT DISTINCT FROM` and it implies no `IS NOT NULL`, so the primary key is the only index the planner can use.
The worker id is never NULL and `ck_jobs_state_inflight_leased` gives every Executing row a worker, so the rows matched are the same.

On native PostgreSQL, `claim_jobs` and `complete_executions` also carry two settings, which hold only while they run: `plan_cache_mode = force_generic_plan` and `enable_seqscan = off`.
Under the default mode the plan cache kept choosing custom plans for `claim_jobs`, so it planned its statements afresh on every call; a generic plan is built once a session instead.
Both are PL/pgSQL functions, whose statements every PostgreSQL version keeps in the plan cache; a SQL function's joined it in PostgreSQL 18.
Statistics taken while a table was small choose a sequential scan, which a generic plan keeps for the session, so the second setting prices scans out.

A generic plan is built on a session's first call and kept until autoanalyze next changes a table's statistics, and on a new database that first call finds the tables empty.
So `complete_executions` reads `jobs`, `jobs_state` and `checkpoints` only by key, one probe per batch row in a `LATERAL` subquery that `OFFSET 0` or its row lock keeps the planner from turning into a join: both paths lock their batch with one `pk_jobs_state` probe per completion, in job id order, and every later read of the three tables, the row each answer reports included, is written the same way.
Written as joins, a plan built while the tables were empty starts from the table instead of the batch: it hashes all of `jobs_state`, or walks every child latch in `checkpoints`, once per batch, until the next autoanalyze.
The target of an `UPDATE` cannot be written that way; each is joined by its key to rows the statement already holds.
`enqueue_jobs` locks and reads a batch's parents the same way, and both enqueue routines walk a laned child's ancestors by one probe a level.
`ListJobResults` reads the result of each execution a typed map passes the same way.
A read keyed by one parameter is left a plain join: both of its sides are single-row lookups.

The shared migrations hold no `DO` block, and CockroachDB rejects a function setting.
So on native PostgreSQL the migrator sets both, last inside the transaction of each install that applies a migration, and `schema-pg.sql` ends with the same block.
A migration that replaces a routine clears its settings, so the install that ran it sets them again before it commits.
YugabyteDB keeps its planner's defaults, since its plans were not measured.
CockroachDB runs `schema-cockroach.sql`, which lacks the native section: its PL/pgSQL runs no DDL.
For the same reason that script guards no earlier definition inside a `DO` block: it leaves a view's or routine's earlier definitions out and creates the object at its last one, which holds while nothing in the schema refers to a view or routine.

### Reads with read-committed snapshot off

Acta runs with `READ_COMMITTED_SNAPSHOT` on or off.
With it off, a plain read takes shared locks and waits on every row another transaction holds, an application's open enqueue or outbox insert included, so three rules decide every read on SQL Server:

1. A read inside a writing transaction seeks its own keys, so it never touches another namespace's or another lane's rows: registration's reads, the enqueue routines' lane reads, the alert floor, and retire's slot read.
2. A read that ranges over rows an application may hold uncommitted skips them with `READCOMMITTEDLOCK, READPAST`, the same locking read with the option on or off, and is either re-checked under the reader's own lock or used only for display.
   That covers the claim's horizon, the recovery walks and stale-latch read, the retention walks, the heartbeat, a retire pass's read of its jobs, the outbox lane check and backlog count ("Outbox lock"), the dashboard's job lists and their totals and lane probes, the namespaces list and the calendar dependents list with their totals, the calendar list's count of a shared calendar's dependents, and a shared calendar's plan read, which its publication's check re-reads under the sys schedule lock.
3. The overview's counts, the lineage map and a definition's performance read dirty with `NOLOCK`: they are for display, so they take no lock and never wait, and they can include a row a transaction has not committed yet.
   A job's lane name in GetJob, the job lists and `jobs_view` is read the same way: an enqueue holds its lane's row exclusive while it takes a position, and a lane's id and name never change after the row is inserted, so the dirty read returns the committed name.
   The lists' lane filter reads only `ux_lanes_namespace_name`, which that update does not lock, so it neither waits nor skips.

A handler write holds its job's row to commit ("Execution fence"), and a child's landing holds its parent's row.
A handler that writes back to back, or whose children land in a stream, leaves no gap for a renewal that skips: its row is held at every ask, beat after beat, until the worker stops the attempt at its lease deadline.
So the worker asks again for a skipped row a few times within the beat, each ask skipping like the first, and then renews a row still skipped with `ExtendJobLease`, one statement for one row that waits for it.
A waiting statement takes its turn behind the transactions that hold the row, which a skipping one never does.
It holds nothing while it waits, so it cannot deadlock, and the waits of one beat end together after a quarter of the heartbeat interval, so a row held that long does not hold the heartbeat: it stays unrenewed and the next beat asks again.
A wait the database ends first, by a lock, statement or command timeout of its own, leaves the row the same way, and the beat keeps every other renewal.

An update or a delete that skips held rows names `UPDLOCK` beside `READPAST`, so its read takes each row's lock or passes the row.
Under optimized locking, which Azure SQL Database always runs and SQL Server 2025 offers, `READPAST` alone reads the row without a lock and then waits for it at the write.
The claim, the lease renewal, the dead-worker mark, the lock sweep and the state reset each write so.

A skipped row is one an application has not committed, which read-committed snapshot hides too, or one Acta itself is changing at that instant: a page or count can briefly miss it, in both modes.
`READPAST` passes row locks only, so a statement that locks a whole page or table still holds these reads until it commits.
That is why `jobs` and `jobs_state` take row locks only (`ALLOW_PAGE_LOCKS = OFF`): every new job lands on pages concurrent writers change, and a locking read that scanned them with page locks queued behind those writers and they behind it, in convoys and deadlocks.
The reads in rule 2 that scan a table whole name `ROWLOCK` for the same reason: the namespaces list, the calendar dependents list with its total, the calendar list's count of a shared calendar's dependents, a shared calendar's plan read, and the job lists' lane probe.
On a large table the engine can lock pages for such a scan, and a page with one uncommitted row in it stops the read.
The enqueue routines only seek, since they run in the caller's transaction, where `READPAST` raises error 650 under SERIALIZABLE.
Retire can leave a job another transaction holds at that instant unfinished under the retired definition.
A tree cancel lists each node's children without skipping, since a skipped child would keep running.
In both modes its cancel of the node has waited by then, on the node's `jobs` row, for a transaction that was enqueuing a child of it ("A read after a lock").
Without the option a statement is not one snapshot either: Explain can read a step and a checkpoint from either side of a transaction that changes both.

### Deduplication race

On SQL Server `enqueue_job` and `enqueue_jobs` probe the deduplication index for each idempotency key under `UPDLOCK`, with no range lock, and insert the keys they did not find.
A stored key, committed or not, is found or waited for, as PostgreSQL's `INSERT ... ON CONFLICT` waits for it.

- A probe under `HOLDLOCK` for a key not yet stored locks the gap the key falls in.
  A key newer than every stored key shares the last gap with every other new key, so enqueues of different keys in a namespace would wait for each other's commit, a caller's whole transaction included.
- Two writers that probe one new key before either stores it both insert it.
  The unique index keeps one: the other waits for its commit and fails with 2601 or 2627, which each routine's `CATCH` raises as 51205.
  The dialect retries 51205 as it retries 1205, and the retry finds the stored key.
  An enqueue in a caller's transaction surfaces the error, as it does a deadlock.
- Batches that share keys can take them in different orders, so two of them can deadlock on those keys; the deadlock is retried.

### Keyed enqueue batches

Single keyed enqueues share writes when every keyed writer is busy, through a batcher of their own.
A key another open transaction holds keeps its whole batch waiting until that transaction ends, and keyed enqueues queue behind the writers it holds.
A wait past the provider's `CommandTimeout` fails the whole batch, and every caller in it gets the timeout.
Unkeyed enqueues never share a write with a keyed one, and their batches keep the plain path.
A waiting batch keeps the lanes it has locked, so any enqueue into one of those lanes waits with it.

### Step, checkpoint and rate locks

A job's steps and checkpoints are the same case on SQL Server: running jobs are the newest, so each job's first step or checkpoint falls in the last gap of `pk_steps` or `pk_checkpoints`, and a probe under `HOLDLOCK` made every executor's write wait for every other's.

`start_job_step`, `record_job_step`, `access_job_checkpoint` (variables and progress), and `arm_or_consume_job_sleep_timer` take no lock of their own: each writes only while it holds the job's `jobs_state` row ("Execution fence"), and every other writer of a step, a variable, or progress locks that row first.
Signals and child latches are written by paths that do not hold the job, a raise among them, so each statement that may insert one takes `sp_getapplock`, exclusive and owned by the transaction, on the row's own name and then reads it under `UPDLOCK`; a refusal raises 51205:

- `wait_job_signal`, `raise_job_signal`, and `ParkOutboxSignal` lock `<schema>.checkpoint:<job id>:<kind>:<name>`.
- `RestartJob` locks the same name for the parent's latch of the job it restarts, before the job's row.
- `complete_executions` locks the same name for each awaited checkpoint, under both wait kinds, and for each parent latch a child in the batch may raise.
  It takes them all in one name-ordered pass, after the lanes and before any checkpoint or `jobs_state` row, so no path holds a checkpoint row while it waits for a checkpoint lock.
- `reserve_rate` locks `<schema>.rate:<namespace id>:<rate name>`, so the calls on one meter serialize without a range lock on a meter not yet stored, whose gap the neighbouring meters fall in.
  A 63-character schema, the namespace id, and a 128-character rate name fit the 255 characters of the resource whole.

`NextSequence` is the same case on a table the application fills: on SQL Server it locks `<schema>.sequence:<name>` before it updates the counter's row or inserts it, so two first takes of one name follow each other and first takes of other names do not wait, outside a `SERIALIZABLE` transaction.
PostgreSQL's and SQLite's upsert needs no such lock: the primary key settles two first inserts, and the later one waits for the earlier transaction and then adds to what it left.
The lock and the row are held to the end of the transaction the take joined, and nothing else of Acta's locks a counter, so its place in the lock order is the application's: a step's body takes it before the step's record takes the job's `jobs_state` row, and a transaction of the application's own takes it where its code does.
`EnsureSequence` stores a counter or raises it the same way, under that lock on SQL Server and by the upsert elsewhere, in a transaction of its own that holds nothing else.

`ClearJobSignal` inserts nothing but takes a raise's order: the checkpoint's lock and then the job's `jobs_state` row on SQL Server, the job's row and then the checkpoint row on PostgreSQL.
`ResetJobState` inserts no signal or latch either and on SQL Server takes those locks too, one for each signal and child latch the job holds, in name order and before the job's row; the paragraph on its delete, below, says why.

On SQL Server a raise, and a child's landing that writes its parent's latch, hold the checkpoint's lock, then lock the job's `jobs_state` row, and only then the checkpoint row, the order a restart and retention take the two rows in; on PostgreSQL a restart of a child holds its parent's latch without the parent's row.
`ResetJobState` holds the job's row, as every write of a running handler does, and then deletes the job's checkpoints.
So its delete passes a checkpoint another transaction holds (`SKIP LOCKED` on PostgreSQL, `READPAST` on SQL Server) and never waits for one.
The checkpoint it passed stays as that transaction leaves it, as if the reset had come first.
On SQL Server one holder writes nothing: `complete_executions` reads the checkpoint an attempt awaited before it tests that attempt's fence, so a completion sent again, or late, for an attempt the job has left holds that row until its transaction ends.
A signal passed for it would stay and answer the job's next wait with a value the handler had already read.
So on SQL Server `ResetJobState` first takes the lock of each signal and child latch the job holds as it starts, before the job's row: such a completion has then ended before the delete, and one that arrives later waits for the reset.
A signal or latch first stored after it read those names is not among them, and such a completion could hold it at the delete.
So once the job's row is locked and the fence has held, and before it writes anything, the reset looks for one whose lock it did not take and raises 51205 when it finds it: owned execution sends the operation again while `DeadlockRetryAttempts` allows, and it then reads the new name and waits for its lock.
The look reads with `READCOMMITTEDLOCK, READPAST`.
With read-committed snapshot on or off it then sees a row such a completion only update-locks, and passes one a transaction is still writing, which stays as that transaction leaves it, as one the delete passes does.
To wait for a writer that asks for the job's row while it holds the checkpoint would be a deadlock.
Such a completion asks for the job's row while it holds that checkpoint, the reverse of the order a restart and retention take the two in, so on SQL Server it can deadlock with either, and the victim's write repeats.
PostgreSQL's completion reads an awaited checkpoint only for an attempt that still holds the job's row, so no reset meets one there.
A restart of a child is the holder a reset can meet on PostgreSQL: it holds its parent's latch whatever the latch's status and rewrites only a set one, so a latch it holds stays through the parent's reset with its deadline, and the parent's next wait for that child can time out at once.

`RestartJob` also holds the job's row first, and then deletes the expired signal whose timeout ended the job, waiting for that checkpoint row rather than passing it.

A restart of a child then puts its parent's latch for it back to pending, and leaves the latch's deadline as it was.
It waits for the latch row whatever its state, so a raise in flight lands first and the restart resets what it wrote.
A parent that has not waited on the child yet has no latch row for the two to meet on.
So on PostgreSQL a raise of a child's latch locks the child's `jobs_state` row with the parent's, the two in job id order as a landing child takes them ("Locks on several rows"), and reads the child's status in the next statement.
A restart takes the child's row first: it waits for the raise and resets what the raise wrote, or commits first, and the raise reads the child restarted and writes nothing.

### Outbox lock

The outbox claim never waits on a producer's open transaction.
Its lane check reads with `READCOMMITTEDLOCK, READPAST` on SQL Server, so a row a producer has not committed counts as absent, as it does under read-committed snapshot, whether that option is on or off.
The backlog count skips the same way.

A skip must never pass a row Acta itself is moving: a lane head that another relay is claiming, rescheduling, releasing, or quarantining would read as gone, and the next row of its lane would be claimed beside it.
So on SQL Server those four statements, the claim with its lease recovery included, first take `sp_getapplock`, exclusive and owned by the transaction, on `acta.outbox:<object id>` of the table; a refusal raises 51205.
Keying on the object id makes two relays that name the table differently share the lock.

- Deleting an ingested row stays outside the lock: it runs after the ledger enqueue committed, and the ledger's lane orders the row from then on.
- The operator's requeue and discard stay outside too: a skipped Quarantined row reads as what it still is, a row that holds no lane.
- The quarantine reads seek and never skip, since the match builds a durable plan a skipped row would miss.
- The create script turns lock escalation off on the table: `READPAST` passes row locks only, so a producer's insert of thousands of rows would otherwise stop the claim until it commits.
  A producer statement that locks a page or the table itself, such as a `TABLOCK` or `PAGLOCK` bulk load, still does.

PostgreSQL's lane check reads committed rows without locks, and SQLite runs one writer, so neither takes the lock.

### Event append lock

`pk_events` is `(namespace_id, created_at_utc, event_id)`, so every session that writes a namespace's events appends at the same end of it, and the namespace's secondary event indexes that rise with the clock grow the same way.
On SQL Server the sessions queue for the latch of that last page once per row, so many workers that land batches together wait on each other for most of the insert.

So the plain path of `complete_executions` takes `sp_getapplock`, exclusive and owned by the transaction, on `{schema}.events.{namespace_id}` around its one insert into `events`, and a session writes its whole batch in one turn.

- `sp_releaseapplock` ends the turn right after the insert, before the commit, so no session waits out another's log write.
- It is the last lock a completion takes, and its holder asks for no other lock before it lets go, so it closes no circle.
- A batch that records no event takes none.
- It protects no row, so a writer may go without it and waits on the page latch as any insert does.
  Every other writer does, the full path of a completion included.
- A refusal raises 51205, retried as a deadlock is.

PostgreSQL appends from many sessions at once and SQLite runs one writer, so neither takes the lock.

### Execution fence

A write a handler makes through its context lands only while its attempt holds the job.
The context carries the attempt's fence, the job id, execution number, and worker, into every such write, and the write checks that the job's `jobs_state` row is `Executing` under that execution and worker, under a lock held to commit, in the transaction that writes.
A cancel, restart, reclaim, completion, or claim that moves the row waits for the write, and a write that waits for one of them reads the row it left and is refused.
Execution numbers only grow, so a worker's next execution fences out its last one as any other worker's would.

- PostgreSQL locks the row `FOR SHARE`, and `FOR UPDATE` in `arm_or_consume_job_sleep_timer`, whose job-level mutex it already was.
  SQL Server locks it `UPDLOCK, ROWLOCK` by primary key, a lock on the existing key and never a range.
  SQLite checks it in the first statement of its one writer transaction.
- On SQL Server the lock comes after a signal's or latch's checkpoint lock above and before the checkpoint or step row.
  On PostgreSQL `wait_job_signal` locks the job row and then the checkpoint row, the order `raise_job_signal` and a child's landing take.
  The variable, progress, and step writes lock the job row first, as `ResetJobState`, `RestartJob`, and retention's job sweep do before they delete such rows, and no other path writes them.
  A child's enqueue locks its parent's `jobs_state` row after the lanes and before the parent's `jobs` row.
- A timed-out child's cancel reads the awaiting job's row without a lock, after it locks the cancelled job's lane and rows.
  Locking that ancestor deadlocks in either order: a completion batch locks parents in id order, which can put the ancestor first, and a child's landing locks itself first.
  The read is enough.
  Reviving a cancelled node takes its rows after the awaiting attempt lost the job, so the read that follows the cancel's own lock sees the loss.
  What stays open is the instant between that read and the commit.
- Fenced: `access_job_checkpoint` Set, GetOrSet, and Delete (variables, progress, a group wait's deadline), `arm_or_consume_job_sleep_timer`, `wait_job_signal` (signals and child latches), `start_job_step`, `record_job_step`, `RecordJobNote`, `ResetJobState`, `RaiseAlert` and `ResolveAlert` (a handler's manual alerts), `AcquireLock` (a handler's explicit distributed locks), `enqueue_job` and `enqueue_jobs` for children a parent's handler starts, and `CancelJob` for every node of a timed-out child's subtree: the wait that expired was fenced, but the attempt can lose the job before its cancel, and a later attempt may have restarted that child and wait on it.
  The replay preloads (`GetJobStepState` and `ListJobChildLatches`) also check the attempt's fence in their `WHERE` clause on `jobs_state` without taking a row lock (`FOR SHARE`), refusing superseded attempts without adding tuple-lock writes.
  Other reads, and concurrency-slot holds and rate turns, which are leases on their own keys, are not fenced.
  Operator verbs are another authority and take no fence.
- A handler's write to a table of its own is outside this fence, and the lock's fencing token (`LockContext.FencingToken`) is what it checks instead: the next number of the ledger's count, which `AcquireLock` draws once it holds the lock's row.
  PostgreSQL, SQL Server and CockroachDB draw it from the sequence `locks_fence_seq`, which hands its numbers out in the order they are asked for.
  Its cache stays 1: with a larger one PostgreSQL and CockroachDB give each session a block of numbers, and a later holder on another session would draw a smaller number.
  SQLite has no sequences, and YugabyteDB hands a sequence's numbers out in blocks per connection, so those two add one to the row `locks_fence_seq` of the `sequences` table instead, a row the other three do not have.
  The next holder takes that row only after the last one's transaction committed, so it draws a later number.
  A number drawn when the statement began would not do, since an acquire can wait on `jobs_state` while another holder comes and goes.
- A refused routine raises `ACTA:EXECUTION_FENCED:`, while `RecordJobNote` answers that it wrote nothing and PostgreSQL/SQL Server `ResetJobState` answer no row (`ResetJobState.sqlite.sql` raises `ACTA:EXECUTION_FENCED:` through `ACTA_ERROR` so the inline batch aborts before its event insert and deletes).
  The context then marks the attempt fenced, cancels its token, and refuses its later writes without a round trip, and the executor ends the attempt as it ends a lost lease: no completion and no retry charged.
  When the body of `RunStepAsync` asks for the database, Acta runs `record_job_step` for success on the transaction the body wrote on.
  The record locks the job's `jobs_state` row until commit.
  A refused fence or a stale version rolls back the body's writes.
  With `recordStart` or `atMostOnce`, `start_job_step` has already committed the pending row before the body runs.
  Success updates that row at the version the start returned.
  For a known at-most-once failure Acta rolls back before recording the failure on another connection.
  An enqueue on that transaction that names the running job as its parent is refused before it runs, because it would lock the job's `jobs` row before the record locks its `jobs_state` row, the reverse of a cancel's order.
  Inside a held fence `record_job_step` still refuses a record that no longer fits: a started step's at a version that moved, a step with no start when a row holds its name, and either one when the job's reset count has moved past the one its body began under (`ResetJobState` adds one to the count, kept in the job's `sys.reset` checkpoint).

### A read after a lock

PostgreSQL answers a statement from the snapshot it began with.
A statement that locks one row and reads another in the same join waits for the lock and then reads the other row as it was before the wait, since only the locked row is fetched again.
So a decision on a row the statement does not lock is read by a later statement, after the lock is held.

- `enqueue_jobs` locks its batch's parents, in id order so that two batches naming the same parents wait for each other, and then reads their status (or share-locks the parent's `jobs_state` row under the fence first when a parent's handler starts a child batch).
  `enqueue_job` reads the parent's status again once it holds the parent's `jobs` row; for a child its parent's handler starts, the fence read is that second read.
  A cancel holds both of the job's rows, so without the second read a child enqueued behind its parent's cancel was stored under the cancelled parent, after the cancel had listed the children it walks.
- `RestartJob` locks a finished charged root's `schedules_state` row in a statement of its own, and the decision after it reads the schedule, its definition, and the count.
  A retire and a deploy that drops the schedule both write that state row, so a restart that waited for one in the statement that also read the schedule re-charged the root to a schedule just orphaned or a definition just retired.
- A caller's REPEATABLE READ transaction keeps one snapshot for all its statements, so its second read is no newer than its first (docs/known-limitations.md).
- SQL Server does the same with update locks, since a statement there reads the rows it does not lock from its own snapshot when read committed snapshot is on: `enqueue_job` and `enqueue_jobs` lock the parents' `jobs` rows alone, the statement after reads their status, a cancel locks both of the job's rows, and a restart locks the state row before its check.
  There a row the plan reaches after the wait reads as committed by then, and one it reached before the wait reads as it was, so the answer of a single statement would follow its join order.

CockroachDB answers a whole routine call from the snapshot the call began with.
A call that waited on a row lock can go on reading from before the holder's commit, unless the holder wrote the row it locked: then the call runs again on a fresh snapshot.
So in the PostgreSQL SQL, which CockroachDB runs too, a holder writes the row it locked, and the `FOR UPDATE` stays in front of the write:

- Every routine and batch that holds a lane writes its `lanes` row back unchanged only where needed for CockroachDB's call-start snapshot: `enqueue_job` and `enqueue_jobs` advance `last_position`; `complete_executions` and `reclaim_stuck_jobs` gate the no-op lane write-back behind `current_setting('crdb_version', true) IS NOT NULL`, while `ReprioritizeJob` changes only priority and writes nothing.
  Retention deletes the lanes it locks; a lane its re-check keeps is left as it was, since retention changed nothing in it.
- `CancelJob` writes back the job's `jobs` row, which an unfenced child's enqueue waits on, when the cancel can apply.
  `arm_or_consume_job_sleep_timer` gates its `jobs_state` `failure_count` write-back on CockroachDB too, and `reserve_rate` uses `FOR UPDATE` on PostgreSQL and YugabyteDB (falling back to create-or-lock only when absent) while keeping the single-statement upsert and turn write-back for CockroachDB.
  `ResetJobState`, `AdmitScheduleFirings`, `PauseSchedule`, and `ResumeSchedule` write back `failure_count` on a recurring slot's `jobs_state` row so `version` and `modified_at_utc` stay and no expected-version check moves.
- PostgreSQL and YugabyteDB read each statement afresh, so skipping the CockroachDB-only write-backs on the hot paths avoids extra dead tuples while preserving snapshot refresh on CockroachDB.

### The instant a PostgreSQL statement stamps

`now()` is the start of the transaction, so which clock an operation reads follows from whose transaction it runs in.
SQL Server's `SYSUTCDATETIME()` and SQLite's clock are read by the call itself and need no such rule.

- An operation that owns its transaction stamps `now()`.
- One that also runs inside another transaction, or after a statement that waited for a lock, stamps `statement_timestamp()`, the instant of the call: an enqueue in the caller's transaction, a step's record on its body's transaction, every statement of a deploy, a schedule's upsert, and the definitions stamp.
  `now()` there is the moment that transaction opened, so a delay would count from before the enqueue.
- One that waits for a lock and then decides what is due reads `clock_timestamp()` once the lock is held: `claim_jobs`, `reclaim_stuck_jobs`, and `reserve_rate`.

### Locks on several rows

Two statements that lock some of the same rows wait for each other without a deadlock only when both take the rows in one order.
PostgreSQL and YugabyteDB lock in the order of the query's sort.
CockroachDB does not:

- It drops the sort of a subquery, so a `LATERAL` lock driven by `(SELECT ... ORDER BY ...) k` takes the rows as the subquery happens to list them.
- A lock in the sorted `SELECT` itself, `SELECT ... ORDER BY ... FOR UPDATE`, reaches a table's ranges at once.
  While the table is one range it waits without holding any of the rows, and once CockroachDB has split the table, by size or by load, it holds the free rows of every range while it waits for the held one.

So PostgreSQL SQL that can wait on several rows sorts their ids inside an array, which keeps its order on every server, and locks by one key probe per element:

```sql
FROM unnest(ARRAY(SELECT DISTINCT ... ORDER BY 1)) AS k (lane_id)
CROSS JOIN LATERAL (SELECT 1 FROM {{schema}}.lanes l WHERE l.lane_id = k.lane_id FOR UPDATE OF l) locked_rows
```

`complete_executions` sorts nothing for its own rows: the finalizer sends each batch in job id order.
A lock under `SKIP LOCKED` never waits, so it may keep the plain form.
`DialectLeakageAssert` refuses the two forms above.

### A row before its index entries

CockroachDB locks an index entry apart from its row.
Once the two are in different ranges, as they are in a large table, a write reaches both at once.
An `UPDATE` with a condition beyond the key reads its row without a lock, and so does an upsert, so either can take an index entry while it waits for the row.
A transaction that holds the row and changes the same entry then deadlocks with it.
A `DELETE` through an index locks the entry it read before the row, which closes the same circle.
PostgreSQL has no lock on an index entry.

So a statement that changes or deletes an index entry locks the row first, in the same statement or in one before it, wherever another transaction may be changing that row.
These do not.
Each pair meets only in one instant, most of them after a crash, and the aborted call runs again:

- `AcquireLock` and `AcquireLockSlot` when two callers take over one expired hold, and `ReleaseLock` against the heartbeat that renews the same hold.
- `StopWorker` against its own worker's last heartbeat.
- `ClaimOutbox` when two relays recover the same expired claims.

### Claim watermark

A claim removes each row it takes from `ix_jobs_state_claim_ready`, and the removed entries stay at the head of the row's band until the database cleans them up.
SQL Server leaves ghost records that its cleanup task removes every few seconds; PostgreSQL marks a dead entry killed only once no transaction can still see the row.
A seek from the head walks every such entry before it reaches a live row, so claims in a busy namespace spent their time walking, and on PostgreSQL one long transaction anywhere in the database let the walk grow until it ended.

Each worker therefore starts its claim at a watermark: a band, `p_claim_from_priority`, and an instant, `p_claim_from_utc`.
The claim seeks that band and the bands above it from the instant, and no band below:

- A claim that comes back full sets the next claim's watermark to its lowest band and the latest due instant among its rows in that band, less 10 ms.
  It never reached the bands below.
- A claim that comes back short found nothing more due where it sought, so the next claim seeks every band from the head.
  After an empty claim from a watermark it follows at once, without the idle wait, when that claim's horizon shows a row due: the horizon reads every band from its head, and the claim left the bands below unsought.
- While claims come back full, a claim seeks from the head anyway once an interval has passed since the last one that did.
  The interval starts at 150 ms, doubles after each claim from the head that took no row out of the reach of the watermark it dropped, up to 1 s, and returns to 150 ms after one that took such a row.

A row out of the watermark's reach waits for the next claim from the head: a row in a band below its band, a row a claim skipped under `READPAST` or `SKIP LOCKED`, or one whose enqueue stamped its due instant before a claim and committed after it.
A claim from the head takes each band's oldest unlocked rows first, so such a row runs no later than the first claim from the head that reaches its band and finds it unlocked; while higher bands fill every claim, a lower band waits, as priority means.
The margin keeps a commit up to 10 ms late within reach.
A wider one would only spare a later commit that wait, while each claim behind a full one walks again the entries that the claims before it removed within the margin.
A claim from the head walks every entry the claims before it removed, so a worker draining a backlog with nothing out of its watermark's reach claims from the head about once a second, while rows that do fall out of reach keep their wait at 150 ms.
The watermark is an instant, so the rows of a band that share one due instant all lie within its reach: a claim among them walks the entries the claims before it removed there, as a claim from the head does.
SQLite frees a removed entry at once, so there the watermark only keeps the claim alike.

### Claim lock

Sessions that claim in one namespace together start their scans at the same rows, and each passes over every row the others have just locked, so a claim reads more rows for the same batch with each worker added.
On PostgreSQL they take turns: `claim_jobs` first takes `pg_advisory_xact_lock(<number of '{schema}.claims'>, namespace_id)` and holds it until its transaction ends ([PostgreSQL lock keys](#postgresql-lock-keys)).

- The claim reads its instant once the lock is held, with `clock_timestamp()`.
  `now()` is the transaction's start, before the wait: a claim that waited would miss what came due meanwhile and lease its jobs from a moment already past.
- It is the first lock a claim takes, and nothing but a claim takes it, so a claim that waits for it holds nothing.
- A claim by job id, as a test host makes, takes none.
- A call without a key, its last argument, takes none.

The other servers take no claim lock.

- SQL Server's `READPAST` passes the rows another claim holds, and a turn only made its sessions queue.
- CockroachDB answers a whole routine call from the snapshot the call began with ("A read after a lock"), so a claim that waited its turn would look for rows the claim before it has taken.
- On YugabyteDB the turn is unmeasured, so its claims run as they did without it.
- SQLite runs one writer at a time.

### Alert lock order

A statement that writes a job's alerts locks the job row first, then the alert rows.
Retention's job sweep holds the rows of the jobs it deletes while it deletes their alerts, and `RaiseAlert` and `ResolveAlerts` lock the same row before they touch an alert: `UPDLOCK` on SQL Server, `FOR SHARE` on PostgreSQL against the sweep's `FOR UPDATE`.
A raise or resolve that meets the sweep on its job waits for it.
A raise that then finds the job gone is refused, so no alert outlives its job.

- PostgreSQL takes `FOR SHARE`, not `FOR KEY SHARE`.
  The key-share path in `heap_lock_tuple` releases the buffer lock, relocks it, and then rechecks only for an update.
  A `FOR UPDATE` taken in that window, such as the sweep's, leaves the row only locked, so the key-share joins it instead of waiting.
  The sweep then waits on the resolve to delete the job row while the resolve waits on the sweep's alert rows.
  The share path rechecks for an exclusive lock after relocking, and on `jobs` it adds a conflict only with `UpdateJobInput`'s update.

- `ix_alerts_job` (`job_id, alert_id`, filtered to rows with a job) holds a job's alerts.
  On SQL Server, retention's job sweep and resolve take the alert ids from it alone, and a second statement reads or locks each row by primary key.
  One statement that seeks the index and then reaches the row holds the index key while it waits for the row, as a lookup or as a join, once `READ_COMMITTED_SNAPSHOT` is off, and a statement that moves or deletes an alert holds the row and then wants that key.
  Every alert delete seeks `pk_alerts`.
  The held job row keeps an alert from joining the job meanwhile, but a deduplicated raise moves an open alert to its own job under that job's row alone, so each write rechecks the job on the row it locked.
  On PostgreSQL and SQLite, their equality on `job_id` seeks it directly.
  Before that index, each SQL Server path scanned `pk_alerts` under update locks, and scans for different jobs deadlocked.
- On SQL Server a row that has a deduplication identity is locked through its `ix_alerts_deduplication_key_identity` key before the row itself.
  `RaiseAlert` seeks that index under `UPDLOCK` after the job row, pinned by name, and its reads of the identity seek the same index.
  Two raises that open one identity's incident at once race on `ux_alerts_deduplication_key`, as two enqueues of one new key race on theirs ("Deduplication race").
  Under `HOLDLOCK` the seek range-locked the identity's next key, so raises of neighbouring identities waited on each other, and a read left unpinned held an `ix_alerts_delivery_due` key while it waited for a row retention had deleted.
  Every retention delete that deletes alerts locks identity rows through the same index before deleting them.
  The alert delete stages its batch without locks and locks with `READPAST`, so it skips a row a raise holds; the job sweep waits for it, since the job is going and its alerts with it.
  A delete that took the row first and the index key second deadlocked against a raise, whichever job that raise was for.
- Acknowledge and manual resolve find one alert by its ref and only read the job, and delivery updates are a single-row compare-and-swap by id.
  None of them waits on a job row while holding an alert, so they need no job lock.
  On SQL Server the two take the alert's id from `ux_alerts_ref` alone and lock the row by primary key in a second statement, as the readers of `ix_alerts_job` do: one statement that sought the ref under an update lock held its key while it waited for the row, and a delete of that alert holds the row and then wants the key.
- On PostgreSQL's SQL every alert writer locks the alert row before it writes it ("A row before its index entries"): a raise its identity's open row, a job's resolve and the job sweep their alerts in id order, and a delivery update its one row.
  Two raises that open one identity's incident at once still race on `ux_alerts_deduplication_key`, and the one that finds the other's row updates it without that lock.
- SQLite runs one writer at a time, and each alert write reads its job inside that one transaction.

### Lane lock order

Every routine that touches a laned job locks the `lanes` rows it needs first, in ascending `lanes.lane_id`, and only then locks `jobs`, `checkpoints`, or `jobs_state` rows, CAS updates included.
`jobs_state.lane_id` never changes after insert, so a routine may read it unlocked to learn which lane to lock.
The lane lock is what serializes a lane: enqueue takes the job's position and decides Ready or Blocked under it, every settle to Succeeded, Failed, or Cancelled promotes the next member under it, and retention deletes a lane that no `jobs_state` row references under it, skipping a lane another transaction holds and re-checking the reference under the lock.

- Enqueue resolves the effective lane (the request's, else the definition's) and locks it before the parent row, so a parent enqueuing a child into a lane cannot hold the parent while a completing sibling in that lane holds the lane and waits for the parent.
- An enqueue batch first inserts the missing lane names, sorted by namespace and name, without locking existing rows, then locks the whole set in id order.
  A lane inserted by an uncommitted transaction is invisible to every other transaction, so no settle can contend for it.
- The completion batch (`CompleteExecutions`) takes the schedule lock of each namespace it settles a firing in, a permanent slot's or a charged root's, first ("Schedule lock"), then locks every lane its rows belong to, in id order, then, on SQL Server, the awaited signal slots, its own `jobs_state` rows and the parents' in one `job_id` order, and the parents' latches; on PostgreSQL its own `jobs_state` rows and the parents' in one `job_id` order, the checkpoint each of its rows awaits, and the parents' latches; a batch with no child that can land terminal locks no parent and takes its rows as it lands them; and then the settled firings' `sys.firing` checkpoints, `schedules_state` rows, and `schedules` rows in the order "Schedule lock" gives, and promotes each settled lane once.
- The upsert retries when retention deleted the lane between the lookup and the lock: the lock finds no row, and the next pass inserts the lane again.
- On SQL Server every lane lock is a seek by `lane_id` on the clustered key: an `UPDLOCK` read, or the enqueue's update of `last_position`.
  A lookup by name and a walk of a namespace's lanes resolve the ids first without a lock, because `ux_lanes_namespace_name` and `ix_lanes_namespace` cover `lane_id`, so a lock taken through either would land on that index's key alone and never meet a lock taken by id.
- A lane runs at most one member at a time: Ready, Suspended, and Executing are the running statuses.
  A restarted member is older than the members already waiting, so it can wait Blocked below the running one.
- Promotion re-reads under the lock: it takes the first unfinished member of the lane by position, promotes it when it is Blocked and no member runs, and otherwise leaves it as the head.
  A single settle ends the one running member, so its promotion never meets another; a batch settle also reaches lanes through rows it did not settle, so it checks for a running member like every verb.
  Pausing the running member, by the pause verb or by its own handler, promotes the same way: a Paused head holds its lane only against younger members, so an older restarted member waiting Blocked below it runs next.
  Promotion never updates through a subselect that a concurrent change could turn into a zero-row update.
- Operator verbs on a laned job (cancel, pause, resume, reschedule, reprioritize, restart, retire) lock the lane before the job's row, Blocked followers included.
  Resume, reschedule, and restart choose Blocked when another member runs, or when an older member is unfinished and the job itself was not running, and Ready otherwise.
- A definition retire cancels its parked jobs in passes, after the transaction that retires the definition.
  Each pass is a transaction of its own over a bounded slice of them, the lowest ids after the last pass's: it takes the namespace's schedule lock exclusive, as the retire does, since it releases schedule capacity a completion releases under the lock held shared; then it locks the slice's lanes in id order, cancels the slice, and only then hands each of those lanes to its first unfinished member by position.
  A member of the retired definition handed on that way is cancelled by a later pass.
  A pass filters its slice by the definition's namespace as well as the cursor, giving the planner `ix_jobs_namespace_created` for a small namespace without scanning other namespaces' jobs while PostgreSQL and CockroachDB still walk `pk_jobs` from the cursor for a dominant namespace; SQL Server and SQLite hold their walk to `pk_jobs` from the cursor, so the passes of one drain read the table once between them.
- `RestartJob` reactivates a finished laned job in place, under the lane lock.
  It refuses the job while an unfinished ancestor or descendant sits in the same lane: the restarted job would run ahead of a descendant its handler may wait for, the cycle the enqueue ancestor guard refuses.
  Both walks run under the lane lock, which every enqueue into that lane also takes.
- `reclaim_stuck_jobs` reads at most 100 stuck jobs a call, so a call is a short transaction however many leases a crash left expired.
  It walks `ix_jobs_state_worker_inflight` in the index's own order, the holding worker and then the job, from the row the caller names, and a call that read a full batch answers the last row it read.
  The recovery pass calls from the start until a call answers none, each call its own transaction, and publishes its wakeups after each.
  The batch is read without locks; the lanes, the workers and the rows are then taken by job id, and a row whose lease was renewed or settled meanwhile is left alone.
  A row or a lane another transaction holds is left for the next pass and holds up none behind it, since the walk has already passed it.
- `reclaim_stuck_jobs` also repairs stranded lanes, whose first unfinished member by position is Blocked while no member runs.
  Each pass visits at most 1,000 of its namespace's lanes, starting at a random lane id and wrapping, seeks each one's head through `ix_jobs_state_lane`, and repairs at most 100 of the stranded lanes it finds, in visiting order, so a pass is stateless and every lane is visited eventually.
  The start is drawn between the namespace's own lowest and highest lane id, one seek at each end of its lanes in `ix_lanes_namespace`, a namespace's lanes in id order.
  A start drawn over the whole table's ids would fall outside a namespace that holds few of them nearly every time, and the wrap would begin at that namespace's first lane on every pass.
  The walk reads the same index: its own namespace's lanes and no other's, however many the table holds.
  A plan test holds SQLite's statement to that index; PostgreSQL and SQL Server take no hint and choose it by cost.
  Repair is a safety net for hand edits, so the cap trades a large backlog's drain time for a pass that stays short.
  The walk reads without locks.
  The pass then locks the stranded lanes and the stuck rows' lanes in one id-ordered pass that skips a lane another transaction holds.
  On SQL Server it re-reads the heads under those locks and promotes them in one statement, then writes the `job.resumed` events (reason `lane-repaired`) in one more.
- A caller transaction that combines several operations can still take a lane after a row it already holds.
  The database breaks that deadlock, and the aborted owned call is retried like any `40P01` or `1205` victim.

### A second completion call

A worker writes its completions one `complete_executions` call at a time: what its executors finish while a call is under way is the next call's batch.
One call is one transaction on one connection, so the database works through a worker's completions on one session, whatever the server could run side by side.
When the worker takes a full batch to write and another full batch already waits behind it, it writes the waiting batch on a second call beside the first.
The second call goes on taking batches while a full one waits, and the worker is back to one call as soon as less than a full batch does.

- A worker whose write keeps up never starts it: less than a full batch waiting is what its next call takes anyway.
- The two calls write different jobs, and each sends its batch in job id order, so they meet as the calls of two workers do: on a shared lane, a shared parent or a schedule's lock, each taken in its own order ("Lane lock order", "Job lock order", "Schedule lock").
- A worker held to fewer than 64 executors never has two full batches waiting at once, so it stays on one call: the queue between the executors and the write holds one batch and one completion per executor, and each executor holds at most one more that waits for room.
- SQLite has one writer, so there the second call takes its turn behind the first, and the worker writes as fast as it did on one call.

### Job lock order

A statement that locks one job takes its `jobs_state` row before its `jobs` row.
The retention delete locks the rows of an expired job in that order and then deletes them, and a control operation (restart, cancel, pause, resume, reschedule, reprioritize, reset state, update input, record note) reads the same two rows under an update lock on the state row; a cancel update-locks the `jobs` row too ("A read after a lock").
On SQL Server without read committed snapshot the plain read of `jobs` takes a shared lock, and a server free to read `jobs` first holds it while it waits for the state row: with the delete holding the state row and waiting for `jobs`, that is a deadlock.
Each of those reads therefore states its join order, `OPTION (FORCE ORDER, LOOP JOIN)`, with `jobs_state` written first.
PostgreSQL and SQLite take no lock for the read.

A deploy keeps the order for a recurring job's slot, which a handler that starts a child holds by its state row while it asks for the `jobs` row.
`RegisterSchedules` locks the existing slots' `jobs_state` rows in id order, in a lock-only statement, before it writes their `jobs` rows, and `UpdateDefinitionOverrides` writes the slot's state row before its `jobs` row; on SQL Server it takes the same lock-only statement first, since its reads lock too.
On SQL Server that statement takes each slot's `jobs` row after its state row as well.

A foreign key to `jobs` is checked under a lock on the `jobs` row it names: `fk_jobs_state_jobs`, `fk_alerts_jobs` and `fk_schedules_jobs`.
PostgreSQL takes a key-share lock for the check, and checks again when a transaction writes a referencing row it has already written: a state row written back as locked and then updated, or a parent suspended and woken in one completion batch.
That second check asks for the `jobs` row with a written state row held.
A PostgreSQL statement that locks a `jobs` row without deleting it therefore asks `FOR NO KEY UPDATE`, which a key-share lock passes: a child's enqueue, a cancel, an input update and a tag write still wait for each other and for the retention delete, and no key check waits for them.
The retention delete asks `FOR UPDATE`, the state row first, so a key check waits only for a job that is being deleted.
SQL Server checks a key when the referencing row is inserted, under a shared lock, which waits only for a transaction that has written the `jobs` row.

An enqueue that names parents from outside a handler locks their `jobs` rows alone, in id order, and reads their status after.
It holds no state row, so no claim, attempt or completion of a parent waits for the enqueue's transaction.
PostgreSQL reads the status without a lock.
So does SQL Server with read committed snapshot on; with it off the read takes a shared lock on the state row while the `jobs` row is held, against the order above.
That lock waits only for a transaction that has written the state row, and no transaction asks for a job's `jobs` row with a written state row held: `UpdateJobInput` writes the `jobs` row first, a cancel and the retention delete lock both rows before they write, and a deploy's lock-only statement has the slot's `jobs` row by then.

### Ledger lock

A deploy's first statement reads the `ledgers` row on its own transaction.
A deploy that finds no row, an unnamed row while it is configured with a name, or a display name or description other than the one it is configured with takes the installer lock on `{schema}-ledger` (`AcquireSchemaLock`: `sp_getapplock`, exclusive and owned by the transaction, on SQL Server; `pg_advisory_xact_lock` on the key's number on PostgreSQL, [PostgreSQL lock keys](#postgresql-lock-keys)) and reads the row again under it.
Under the lock it writes only what the row still lacks: the row itself where the table is empty, the name where it is null, and the display name and description its host configures.
So of the deploys that arrive together one adds the row and one writes the name, and the one that writes the name logs the warning that the name is permanent.
A deploy that finds nothing left to write holds the lock until its own deploy ends.
A deploy into a ledger that needs none of it does not take it.

- SQLite has no such lock to take: the statement does nothing there.
  A deploy opens with the file's write lock (`BEGIN IMMEDIATE`) whatever the ledger needs, so two deploys run one after the other.
- SQL Server's applock waits up to 60 s, past the session's command timeout, so it runs under the installer's own timeout and a refusal fails with the statement's own message.
  PostgreSQL's advisory wait has no bound of its own.
- The read, a deploy's and a host's load alike, is a plain committed read on every provider: no `NOLOCK`, which could answer a row a rollback removed, and no `READPAST`, which could skip the row and answer none.
  With `READ_COMMITTED_SNAPSHOT` off it waits for any transaction that holds the row, a second first deploy or an operator's open hand edit included, and that wait ends at the session's command timeout; no application writes the table.

### Schedule lock

Each namespace has one schedule lock, held until its transaction ends: `sp_getapplock` on `{schema}.schedules.{namespace_id}` with a `Transaction` owner on SQL Server, and `pg_advisory_xact_lock(<number of '{schema}.schedules'>, namespace_id)` or its `_shared` form on PostgreSQL ([PostgreSQL lock keys](#postgresql-lock-keys)).

- `RegisterSchedules`, `UpsertSchedule` (through `GetScheduleUpsertTarget`), `RemoveSchedule`, `RetireDefinition` and its cancel passes (`CancelDefinitionJobs`), `UpdateDefinitionOverrides`, `SuspendNamespace`, and retention's `PurgeOrphanedSchedules` take it exclusive.
  A deploy holds it from `StartDeployment`, its first statement in the namespace, so `RegisterDefinitions` takes none of its own.
  A tenant's suspension and resume (`SuspendTenant`, `ResumeTenant`) take, exclusive and in id order, the lock of every namespace that holds a schedule of the tenant, before they park or unpark those schedules.
  A namespace's suspension takes it in a statement of its own before the namespace row; SQLite's one writer orders a suspension and an admission without it.
  An override takes it because it locks the definition row before the slot's `jobs` row, the reverse of registration, whose schedules check the definition row after the slot write.
- Every write of a `definitions` row stamps `modified_at_utc` after the lock and past the namespace's newest stamp, by one microsecond on PostgreSQL and one millisecond on SQL Server and SQLite.
  A namespace's definitions are written under its exclusive lock, so their stamps rise in commit order, and a worker's heartbeat, which compares the namespace's newest stamp with the one it saw last, reloads after every edit.
- Admission (`AdmitScheduleFirings`), a completion that settles a permanent slot or a per-occurrence root, crash recovery's reclaim (`reclaim_stuck_jobs`, at its entry), the schedule verbs (pause, resume, trigger), a reschedule of a permanent slot, and each batch of retention's job delete (`PurgeExpiredJobs`) take it shared, so admissions, settlements, verbs, and deletes run together and wait only for a registration, a retire, an override, or a suspension.
  The job delete takes it because it deletes a stopped recurring job once nothing schedules it: a schedule written for that job has committed before the batch reads, or starts after the batch has ended.
  A completion with neither a slot nor a charged root in its batch takes none.
- Admission and a manual firing, from a trigger or a slot's reschedule, read the namespace's status after the grant and admit nothing into a suspended namespace, so a plan read before a suspension either lands before it or applies nothing.
- On SQL Server and PostgreSQL, locks are taken in one order: the ledger lock and the `ledgers` row ("Ledger lock"), then the namespace name, then the schedule locks, then the calendar name, then rows.
  A path that holds a later one never waits on an earlier one.
  SQLite's one writer needs none.
  - The namespace name is held before a namespace with no row yet is inserted, by a deploy and by a calendar draft: on SQL Server the application lock `{schema}.namespaces.<name>`, on PostgreSQL the unique index entry the insert holds, which a second insert of the name waits on.
  - The calendar name is a draft's, held while it checks the other scope for the name: `{schema}.calendars.<name>` on SQL Server, `pg_advisory_xact_lock(<number of '{schema}.calendars'>, <number of the name>)` on PostgreSQL.
  - The schedule lock comes before any other row lock: a shared holder that took a row first could wait on a registration that waits on that row.
- A statement that starts after the grant reads committed schedule config, because a read-committed-snapshot statement and a PostgreSQL read-committed statement take their snapshot when they start.
  The config joins therefore take no row locks, and the retirement and orphan filters stay in every reader and writer.
  On CockroachDB at `READ COMMITTED`, a `complete_executions` routine call keeps its call-start snapshot across the shared schedule lock wait, so a completion that waited behind a concurrent deploy, retire, or definition override applies the definition's previous settings to that one completion ([known limitations](./known-limitations.md#execution-model)).
- Rows inside it still lock in order: `jobs_state` rows first (own batch and any released parents in id order), then `sys.firing` checkpoints and every affected `schedules_state` row in one ascending `schedule_id` pass, then `schedules` rows, slots and schedules in id order.
  Every shared-schedule-lock writer that touches both `schedules_state` and `schedules` (`AdmitScheduleFirings`, `PauseSchedule`, `ResumeSchedule`, `complete_executions`, and `reclaim_stuck_jobs`) locks all affected `schedules_state` rows in `schedule_id` order before locking or updating `schedules`, so per-occurrence schedules (which have no slot `jobs_state` row) and multi-schedule definitions cannot invert lock order.
  Cancel, completion, reclaim, and retire write the checkpoint before the `schedules_state` rows; admission and restart take the `schedules_state` rows before the checkpoint, and resume writes no checkpoint.
  The two orders cannot deadlock, because every writer of a job's `sys.firing` checkpoint already holds that job's `jobs_state` row.
  An admission plan is made without locks and applies only while the slot's version and, for every schedule it read, the state version and the declaration version still hold, a member it left unchanged included; a stale group replans on the next pass.
  A declaration change that moves no cursor (capacity, misfire or expiry policy) bumps only the declaration version, so it still fails a plan read before it.
  A per-occurrence admission locks the schedule's state row, inserts the root and its envelope after it, and applies only while that state version holds, which every settlement bumps.
  On PostgreSQL, registration locks its slots' `jobs_state` rows in key order, because a completion that settles a child locks its slot parent's row without the schedule lock.
- A PostgreSQL statement that updates one `schedules_state` row twice keeps only one of the updates, so completion and reclaim each fold slot wakes, capacity released by settled roots, and the firing-failure policy's park into one write per row, and a retire pass releases each schedule's capacity for all the roots it cancelled in one write.
- A worker start runs no `RegisterSchedules` and takes none of these locks; a deploy does both, once per run.
- A calendar publication takes, exclusive and in id order, the lock of the family's namespace and of every namespace whose schedules it retimes; for a shared family that is the `sys` namespace's.
  A deploy and `UpsertSchedule` (`GetScheduleUpsertTarget`) each take the `sys` namespace's lock shared before their own, so a schedule binding a shared family reads the version a concurrent publication leaves, and the publication, which rejects and plans again when a schedule naming the family is not in its plan, sees the schedules they wrote.
- SQLite runs one writer at a time and takes none of these locks.

### PostgreSQL lock keys

A PostgreSQL advisory lock takes numbers, and Acta computes each one from its key in C#, never on the server (`AdvisoryLockKey`: 32-bit FNV-1a over the key's UTF-8 bytes, read as a signed INT4), so every process and every PostgreSQL-compatible server takes the same lock.

- A key the schema decides, `{schema}.schedules` or `{schema}.calendars`, is written into a statement where `{{schema}}` is rendered, as `CAST(<n> AS INT4)`: the two-key lock takes two INT4, and a bare literal is 64 bits on CockroachDB.
- A key that arrives as a value, a calendar name or an installer key, is bound as its number.
- `complete_executions` and `reclaim_stuck_jobs` take the schedules key as their last argument, and `claim_jobs` the claims key, `{schema}.claims`, not as a number in their body, so a published script relocated to another schema installs routines that lock what their callers lock.

### Job and event ids

On SQL Server a job id is drawn in one of 64 ranges: the writing session's range above a number from the sequence `{schema}.jobs_job_id_seq`.

```sql
(@@SPID & 63) * 100000000000000 + NEXT VALUE FOR {schema}.jobs_job_id_seq
```

- One ascending key puts every insert on the last page of `pk_jobs` and of `pk_jobs_state`, where the sessions queue for the page latch, and that queue, not the log, caps the server's enqueues.
  Ranges spread the sessions over up to 64 pages, and a session's own ids ascend, so the rows of one batch land on adjacent pages.
- `ix_jobs_state_retention`, keyed by namespace, `retention_until_utc` and job id, would queue the same way: a landing stamps the date from the clock, so each would take the index's newest page.
  SQL Server keeps that date to the whole second (`datetime2(0)`), so a second's landings sort by job id and spread over the id ranges.
  The purge takes its cutoff down to the second it falls in and keeps a job until its rounded date is before that second, so a pass takes a job up to about a second and a half later than an exact cutoff would, never earlier.
  Rounding down also keeps the alert floor exact: a cutoff rounded up could take a zero-retention job whose last event the alert projector has not read yet.
- `ux_jobs_ref` is keyed by the job's ref, a random GUID, so its inserts land all over the index and need no ranges.
  On SQL Server it keeps `FILLFACTOR = 80`, which takes effect when the index is rebuilt: an index rebuilt full splits nearly every leaf page under the inserts that follow, about seven times the splits of one rebuilt at 80, with a fifth more log.
  Index maintenance that rebuilds with the index's own fill factor keeps the room.
- The sequence stops at 10^14 - 1, so no range reaches the next and an id is unique.
  The largest id stays below 2^53, where a JSON number stays exact.
- The column default draws the id.
  `enqueue_job` and `UpsertSchedule`'s permanent slot draw it first and insert it, since `SCOPE_IDENTITY()` sees no sequence.
  The schema's `UPDATE` grant covers the sequence.
- The sequence caches 1000 values, one block every session draws from.
  A refill writes the block's end under a latch, and at 256 sessions a block of 100 queued them there, at a fifth of the throughput of 1000.
  A larger block costs only a gap after an unclean shutdown.

On PostgreSQL, CockroachDB and YugabyteDB, `jobs.job_id` and `events.event_id` are identities with `CACHE 100`; ranges measured no faster there.
An uncached sequence costs a distributed server a write of its own for every id, and these two hand out an id for every job and every event.

- A PostgreSQL or YugabyteDB session reserves 100 ids at its first draw and hands them out before it reserves more; CockroachDB reserves them for the node (`PER NODE CACHE 100`).
  When Npgsql opens a pooled connection again, its reset discards the ids the session reserved and did not use.
- `enqueue_jobs` draws a batch's ids with `nextval` on the identity's own sequence, `{schema}.jobs_job_id_seq`, so the cache holds there too, and hands them out in the batch's order.
  The routine's grant names the same implicit sequence.

On every server an id is unique, but not dense and not in write order across sessions: a session can write a lower id after another session wrote a higher one.
No rule reads either order.
A lane runs its members by position ("Lane lock order"), and the alert projector reads a namespace's events by stamp, then execution number, then id.

SQLite keeps an ascending `AUTOINCREMENT` for jobs: its one writer shares no page with another.
The other identities, `alerts`, `lanes` and the catalog tables, keep the server's default: one id at a time on PostgreSQL and CockroachDB, `ysql_sequence_cache_minval` on YugabyteDB.
SQL Server's identities, `events` included, reserve ids for the whole server.

## Provisioning, compatibility, and SQL access

Tables, columns, indexes, constraints, durable types, routine bodies, and view bodies all belong in migrations.
A body edit is a migration: `schema add` drafts the changed body into the next one (see [migrations](../CONTRIBUTING.md#schema-migrations)), and nothing at bootstrap rewrites a body outside a migration.
A bootstrap that finds a newer migration in the database applies nothing, and the published script refuses such a database.
Embedded query changes require no migration.

A released routine keeps its name, its parameters and, on PostgreSQL, its result: a worker of an earlier release calls it by them.
A routine that needs another shape ships under a new name beside the old one, and no migration drops a released routine.
`Acta.Emit` refuses a tree whose routine file is gone or declares another header ([what a release shipped](../CONTRIBUTING.md#what-a-release-shipped)).
A body edit therefore installs onto a database of any earlier 1.x release by `CREATE OR REPLACE` or `CREATE OR ALTER` alone.
Reprovisioning is required only where a table definition moved, which happened only before 1.0.0 and cannot happen again under the frozen baseline ([freeze policy](./compatibility-and-support.md#freeze-policy)).
From 1.0 onward, an inline operation may be promoted to a routine deliberately.
A routine may become inline SQL in a 1.x release, and the routine stays installed for the workers that still call it.

During a rolling deployment all workers share the installed routine body.
N+1 provisioning changes the implementation that N workers invoke, and a rollback never reinstalls N's bodies over N+1's: N workers keep running on N+1's routines, because a bootstrap applies only the migrations the database lacks and the published script refuses a database a newer release upgraded.
Changes must therefore preserve the supported parameter, result, and semantic contracts in both deployment directions.
Compatible table DDL alone is insufficient.
Body replacement outside a migration does not remove this executable compatibility obligation.

Dashboard/API are the normal administration surface; human database access can be restricted without making Acta opaque.
Ordinary SELECT inspection and the documented direct SQL enqueue recipes remain supported, including SSMS, DBeaver, and psql.
SQL enqueue becomes visible to worker polling after commit; it does not itself send an application transport wake-up.
See [SQL recipes](operator-guide.md#sql-recipes).
This policy does not declare every internal routine an independently supported operator API or require an EXECUTE-only runtime account.
Installed views remain the curated query surface; storage tables and custom payload encodings retain their existing compatibility and decoding limits.
