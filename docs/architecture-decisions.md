# Architecture decisions

The non-negotiable identity of Acta and the rationale behind it: the "why" manifesto.
Every other document defers to this one.
Reopening anything here is a category-reshaping change, not a refinement.

The vocabulary itself (Job, Execution, Attempt, Status, namespace, provider, the three identities, the substrate tables) is defined once in [concepts](./developer-guide.md#concepts-and-glossary).
This document explains why the model is shaped that way; it does not re-teach the mechanics.
Where the code lives is in [source layout](../CONTRIBUTING.md#source-layout).
Whether Acta fits a problem is [`choosing-acta.md`](./choosing-acta.md).

## What Acta is

Acta is SQL-native durable work for .NET.
It records jobs, retries, schedules, checkpoints, events, workers, and operator controls in your database, so durable work lives in SQL and the runtime state is inspectable with ordinary queries.

One work-unit shape for every kind of work, source-generated dispatch with zero runtime reflection on the hot path, one handler and one SQL file per dialect for every operation, durable coordination composed from ordinary jobs, and an append-only event history of every lifecycle transition and execution attempt.

**Leaderless** means every worker is a peer, every claim is a competitive race, and there is no persistent leader role, election, or lock.
Crash recovery rides every worker's heartbeat, and the other system maintenance runs as ordinary recurring `[Job]`s claimed via the same `Status: Ready -> Executing` discipline as user code; singleton-per-namespace comes from row-level claim mutual exclusion, not coordinated leadership.

## What Acta is not

Deliberate non-goals.
Adding any of these is a category-reshaping change.
Acta does not provide:

- deterministic workflow replay or an event-history replay engine.
  Acta uses checkpointed re-entry over named steps and checkpoints, not history reconstruction.
- BPMN or a visual workflow designer.
- a message bus, broker, or transport abstraction.
- a sidecar or auxiliary service to deploy.
- a hosted control plane, leader role, or cloud scheduler.
- hosted workflow SaaS orchestration.
  Acta has tenant support for job scope, audit, and query; it is not a hosted multi-tenant orchestration service.
- a generic workflow-graph table or generic checkpoint-JSON blob.
  The substrate is typed tables (`checkpoints` discriminated by kind with typed columns, plus `steps`), not an untyped graph.
- guaranteed exactly-once effects against arbitrary external systems.
  No durable executor can make a card network, email provider, webhook receiver, and SQL database share one exactly-once commit.
  Acta gives you at-least-once jobs, checkpointed durable steps, idempotency keys, and at-most-once steps (`atMostOnce: true`); applications still own external side-effect safety.

## The four claims

1. **Acta observes work lifecycle, not message flow.**
   Every Job has a durable record, each attempt's outcome and each control is recorded in the event history, every job tree has lineage, all queryable in SQL.
   The event history persists past Job retention.
2. **SQL is the operational interface; curated views are the supported query surface.**
   Acta's runtime queries the same database operators query.
   No proprietary query layer, no opaque storage format.
   Operators write ad-hoc queries against production data without coordinating with the framework; the curated views are the stable surface, storage tables are not a compatibility contract.
   From 1.0 a view column is renamed or removed only in a major release; any release may add one.
3. **No control plane, no leader.**
   Every worker is a peer.
   System maintenance is recurring `[Job]`s claimed competitively per namespace, and crash recovery is a pass whichever heartbeat finds due takes, not leader-elected work.
   No `Supervisor`, no `ILeaderTask`, no auxiliary services.
   The worker process is the unit of operation.
4. **Distributed correctness without distributed operations.**
   Maintenance scheduling, lease reclamation, RCSI-correct concurrency, rate limiting, transition event history, idempotency horizons, deadline-bound retries are done in code.
   The target is one operator on commodity SQL Server / Postgres with nothing else to run.
   Execution is at-least-once over SQL claims and leases; handlers own side-effect idempotency.

## The core principle

**Everything externally scheduled, claimed, retried, paused, cancelled, and audited as work is a Job; Job-internal state lives in the `checkpoints` and `steps` substrate tables, not as Jobs.**
The mechanics (which handler API writes which checkpoint kind, the `(JobId, Kind, Name)` keying, how retention removes them) are in [concepts](./developer-guide.md#concepts-and-glossary).

The reason is the two-tier model: it keeps heavy machinery (claim queue, lease, audit, alerting) at the unit-of-work tier and lightweight per-Job substrate at the Job-internal tier, so one unit-of-work tier (the `jobs` row plus its 1:1 `jobs_state` row) carries every external access pattern while internal state does not pay the per-claim cost.

## Substrate-generality principle

**Acta tables are substrates, not record types.
Acta APIs are surfaces, not per-feature endpoints.**

Adding a table requires showing that no existing substrate's access pattern, lifecycle, or invariants can carry the new use case.
Generic columns, new discriminator values, and application-layer logic are the preferred extension mechanisms.
**Table count is a budget.**

Examples:

- Coordinating jobs are ordinary jobs, no dedicated coordinator table.
- The `IdempotencyKey` column doubles as the operator-facing secondary key: no separate name-resolution table.
- Domain metadata lives as fields on the input record, cross-cutting searchable metadata as `Tag` rows: no `JobMeta` table.
- System jobs (`sys.alerts`, `sys.retention`, and `sys.outbox` where a relay is registered) are ordinary `Job` rows in the target's own `JobNamespace`, not a global namespace.
- Per-attempt history is one outcome event per `(JobId, ExecutionNumber)` (succeeded, failed, orphaned, yielded, or terminally failed), carrying the worker and the handler's duration: no separate execution table.
  An attempt in flight is its `jobs_state` row.
- Lanes earned the `lanes` table.
  A laned enqueue needs a row to lock until it commits, so two producers cannot interleave out of order, and the lane name is stored once.
  A hash on `jobs_state` has no row to lock and can merge two lanes; `locks` rows are expiring leases, a different lifecycle.
- The ledger earned the `ledgers` table.
  A ledger is one Acta database, and its identity is the table's one row, which no namespace owns, read at every start.

A worked example (see [the settled decisions below](#settled-decisions) § Substrate): the simple substrate is one merged `checkpoints` table discriminated by `Kind`, spending one table on five features; only `steps` earned its own table by carrying a genuinely different shape (status, stored results, an at-most-once step's failure).

The principle extends to APIs: adding a method requires showing no existing surface can carry the use case via composition (`IJobs.GetIdAsync` + standard `JobId` lifecycle, vs proliferating `*ByName` overloads).
API count is a budget, same as table count.

## Vocabulary discipline

**`Execution`** is what gets recorded: every run of the handler, success or failure, as one outcome event (`job.execution-succeeded`, `job.execution-failed`, `job.execution-orphaned`, `job.execution-yielded`, or terminal `job.failed`).
**`Attempt`** is what counts against the retry budget (`MaxAttempts`) when it fails.
Names that drift this are rejected: `MaxFailedExecutions` (a successful execution is also an execution), `MaxRetries` (off-by-one trap, `MaxAttempts = 3` means three tries), a `JobAttempt` table (the outcome event is the per-attempt record).

**`Status`** is the uniform name for the operator-facing lifecycle enum; per-execution outcome is the event code itself; steps and checkpoints carry `step_status_code` and `checkpoint_status_code`, each status column named for its table, and their views decode it under the same name without `_code` (`step_status`, `checkpoint_status`).
The `jobs_state` row stores current state and events explain transitions: the machine fact is the event code (with `details.reason` where one code spans causes), the prose is `event_message`, both on the event, never on the `jobs_state` row.

A **firing** is one scheduled occurrence of a recurring `[Schedule]`; the **execution** is the handler run that processes it (1:1 in steady state; misfire policy decides missed firings).

## Architectural constraints

A proposal is read against these constraints before anything else.
Each one is stated here and argued where it is linked, and a proposal that needs one broken is a proposal to change this document, made before any code.

- **One unit of executable work.**
  Everything that is externally scheduled, claimed, retried, paused, cancelled, and audited as work is a job: a workflow, a recurring schedule's work, a coordinating parent, and the system's own scheduled maintenance ([the core principle](#the-core-principle)).
  A second kind of work unit, with a table or a claim path of its own, is refused.
- **One retry model.**
  A handler's failure is retried in one place: a new attempt of its job, under the job's `MaxAttempts` and backoff.
  A step retries through its job and has no budget or policy of its own ([Behavior](#behavior)).
  An alert's delivery and an outbox row's relay are the engine's own deliveries, and each is tried again on its row's own count.
- **One coordination authority, the relational database.**
  Every decision about which worker runs what, in what order and when (a claim, a lease, a lock, a lane's order, a rate turn, a schedule's cursor) is a row changed in a transaction of the ledger's database.
  Workers elect nothing and share no state ([the four claims](#the-four-claims)).
  A wake-up and a claim watermark, which a worker keeps in memory, are hints: losing one costs time and never correctness.
- **One durable execution path.**
  Every job is claimed, run, and completed the same way, and every completion commits in a database transaction; no mode trades durability for speed ([Behavior](#behavior)).
- **Identity independent of execution history.**
  What names a durable effect (a step's idempotency key, a child's name, an occurrence's key) is made from what the effect is: the job, the name, the scheduled instant.
  No execution number, reset count, or state of a stored row enters it, so a retry, a crash, a reset, or a deploy that keeps the name leaves it as it was ([the step's idempotency key](./developer-guide.md#the-steps-idempotency-key), [Storage and naming](#storage-and-naming)).
  History decides whether a write lands, as an attempt's fence does, and never what a thing is called ([Behavior](#behavior)).
- **No mandatory external infrastructure.**
  Acta runs inside the application's process against the database it already has.
  Nothing it does needs a broker, a sidecar, a cluster of its own, or a service run beside the application ([what Acta is not](#what-acta-is-not)).
- **No persistence cost for an unused capability.**
  A capability adds no row and no statement to the path of a job that does not use it.
  A lane's row, a concurrency lock, and a step's stored start exist only for the jobs that asked for them, and the `sys.outbox` job only in a namespace that registered a relay ([Behavior](#behavior), [transaction and retry ownership](./sql-internals.md#transaction-and-retry-ownership), [the substrate-generality principle](#substrate-generality-principle)).
- **Every correctness guarantee has executable verification.**
  A guarantee is written together with what proves it: a conformance spec on every provider it holds for ([conformance contracts](./reference/conformance-contracts.md)), a diagnostic at build, a CI gate, or a scenario of the release validation ([evidence behind the claims](./compatibility-and-support.md#evidence-behind-the-claims)).
  What cannot be verified in one of those ways is not promised ([Invariants](#invariants)).

## Settled decisions

Every load-bearing decision, one line each, the call plus its reason.
Vocabulary is defined in [concepts](./developer-guide.md#concepts-and-glossary); the rationale behind the model is the principles above.
Reopening an entry means writing a proposal, not editing this file.

### Identity

- **Leaderless.**
  Every worker is a peer and every claim is a competitive race; no leader role, election, or lock.
  *Reason:* removes failover and split-brain as operational concerns.
- **One work-unit shape.**
  All work units (one-shot, recurring, coordinating parents, system maintenance) share one shape (a `jobs` row plus its 1:1 `jobs_state` row) and no per-kind tables; the one stored kind code separates an ordinary job from a scheduled definition's permanent job.
  *Reason:* one substrate carries claim, lease, audit, and retention without per-kind branching.
- **SQL is the operational interface; curated views are the supported query surface.**
  The runtime and operators query the same database; no proprietary query layer.
  From 1.0 a view column is renamed or removed only in a major release; storage tables are not a compatibility contract.
  *Reason:* operators write ad-hoc production queries without coordinating with the framework.
- **No reflection on the hot path.**
  Source generators emit all dispatch and persistence code; AOT-clean by construction.
  *Reason:* trim-friendly, no reflection cost per attempt.
- **Category: durable jobs and workflows for .NET.**
  A workflow is a job whose handler records steps and variables, starts child jobs, and waits; it runs on the same rows and claim path as any other job.
  Never positioned as a workflow server, a visual designer, or a message bus.
  *Reason:* a newcomer recognizes what one handler can do, and the one-substrate rule above still holds.

### Substrate

- **Installed routines carry the hot ledger mutations on PostgreSQL and SQL Server; every other operation is inline SQL.**
  Enqueue, claim, complete, the step writes, checkpoints, leases, meters, job signals and sleep timers, and recovery are routines; retention, registration, alerts, locks and lock slots, the outbox inbox, reads, control verbs, and the rest run as embedded SQL, and SQLite runs every mutation inline inside an owned transaction.
  `SqlCommandCatalogTests` pins the list, so adding a routine is a decision.
  See [SQL execution policy](./sql-internals.md).
  *Reason:* a routine buys one round trip and a server-side plan, and costs a DBA-run package revision on every edit; only the hot paths earn that.
  Recovery stays a routine although it is periodic; retention is inline, since a sweep is allowed to be slow and an inline change needs no migration.
- **Source code is the source of truth.**
  Entity classes + XML docs are canonical; `data-model.md`, `code-families.md`, `operations.md`, `conformance-contracts.md`, the provisioning scripts, and each provider's baseline migration are emit-generated and CI drift-gated.
  *Reason:* one declaration site, no doc drift.
- **Every operation is one handler over `IDbSession` and `ISqlDialect`, written once, with its SQL beside it per dialect.**
  Providers own executable SQL and dialect binds, not handlers.
  No production generic `InsertAsync`/`UpdateAsync`/`DeleteAsync`.
  *Reason:* SQL enforces atomicity while one shared C# implementation holds provider-independent policy.
- **`JobEvent` is the execution history AND the audit timeline.**
  One outcome event per `(JobId, ExecutionNumber)` carries per-attempt history; no per-attempt table.
  Every event names its subject by the generic `(entity_code, entity_id)` pair, shared with tags.
  *Reason:* one append-only substrate, one retention sweep.
- **`JobEvent` carries an optional `details`/`details_format_id` payload pair**, paired by `ck_events_details_pair`; format `0` means no details, JSON is the default encoding, the same pair convention as `input`, `result`, and checkpoint `value`.
  Richer event-specific data still goes to logs and metrics; durable state lives on the entity row.
  *Reason:* keeps `JobEvent` frugal while still giving structured context beyond the event code and `event_message` a home.
- **One merged `checkpoints` table; `steps` stays separate.**
  Variables, signals, timers, progress, and child latches share one `(job_id, checkpoint_kind_code, checkpoint_name)` table; steps keep their own (status, stored results, an at-most-once step's failure).
  *Reason:* one physical shape for every simple slot; only steps carry a genuinely different shape.
- **Single-tier retention on `JobEvent`.**
  One knob (`JobsOptions.Retention`, default 90 days) sweeps every row, and a namespace's events and finished jobs wait behind the alert floor (the instant the alerts projector has read to), so a transition an enabled alert still needs is never swept unprocessed.
  *Reason:* the two-tier variant added a knob nobody tuned; the floor is a correctness guard, not a tier, and one instant for the whole namespace keeps it one comparison, at the cost that a stuck projector delays every deletion of jobs and events in its namespace ([known limitations](./known-limitations.md#execution-model)).
- **`JobResult` is keyed by `(JobId, ExecutionNumber)`**.
  *Reason:* the natural identity callers already address by.
- **Timer checkpoints are arm/consume only.**
  `Pending → Consumed`; no `Cancelled` state; `ResetJobState` deletes rows outright.
  *Reason:* a state the runtime cannot reach is schema debt.
- **A `Lock` carries no acquisition timestamp.**
  Lifecycle is `expires_at_utc` plus a per-hold `hold_token` that extend and release compare.
  *Reason:* no code path ever consulted the acquire instant.
- **`jobs` + `jobs_state` split: immutable identity vs mutable state.**
  `jobs` is written at enqueue and no execution path updates it (the later writes are an operator's input update and, on a permanent job, what a deploy or an override changes); the 1:1 `jobs_state` row owns every column the engine rewrites, with `jobs_state.version` as the CAS token, and execution ownership lives on it, not in a lease table (that variant cost ~30-40% drain throughput and was reverted).
  *Reason:* the hot path rewrites a narrow row, and identity is immutable by construction.
- **`schedules` + `schedules_state` split: declaration vs cursor.**
  `schedules` is what a deploy wrote: the expression, zone, the calendar names it binds, policies, and the operator's pause, with `schedules.version` as its CAS token; the 1:1 `schedules_state` row owns the cursor (`next_occurrence_at_utc`), the wake (`next_evaluation_at_utc`, `evaluation_status_code`), and the per-occurrence `outstanding_count`, with `schedules_state.version` as the admission fence.
  *Reason:* every admission pass rewrites the narrow cursor row and fences on its version, while a redeploy compares declarations by fingerprint and leaves a matching one untouched; every writer that changes eligibility (pause, resume, orphan, retime, retire) bumps the state version, so a plan read before the change applies to nothing; a declaration change that moves no cursor (capacity, misfire or expiry policy) bumps only `schedules.version`, which the apply checks for every schedule the plan read.
  Lock order on the permanent job's path: its `jobs_state` row, then `checkpoints`, then `schedules_state`.
- **Reasons are events, not row state.**
  Why a job failed/paused lives on `JobEvent`, never on a `jobs_state` reason column; snapshots and outcomes expose state only.
  *Reason:* a denormalized current-reason goes stale on re-arm; an append-only event cannot.

### Boundaries

- **Three-key job identity.**
  `JobId` internal (bigint), `JobRef` public (`job_` + the 32 hex digits of a C#-allocated UUIDv7, handed out on a named ledger as an address with `@` and its name, and stored bare), `IdempotencyKey` caller-defined; `alerts` denormalize `job_ref` at INSERT (low-volume retained incidents), while events carry only the numeric entity pair, and the event read joins the subject's row for its public identity, `subject`, null once the row is gone.
  Over HTTP an event's `eventId`, and its `entityId`, the one internal id the API carries because it still names a subject whose row is gone, are strings of digits.
  *Reason:* numeric ids leak ordering/volume and exceed JavaScript safe integers, so the two that cross the wire cross as text; a GUID on every execution event is width nothing reads back.
- **A ref leaves the engine addressed to its ledger and is stored bare.**
  On a named ledger every job, worker, and alert ref Acta reads from the ledger and hands out carries `@` and the ledger's name, while no row, key, or text Acta itself builds holds it.
  Equality is of identities: `==` compares the UUID alone, so a bare ref equals its address, and an address that does not name the ledger is refused before its identity is used.
  *Reason:* a name that is only printed is given to a ledger with no data fix, and a ref read back bare, from a stored row or a JSON payload, still equals the address the engine handed out; the refusal at use is what keeps a ref addressed to one ledger from being served by another.
- **`JobNamespace` is the service-owned execution boundary.**
  Each worker owns exactly one namespace; a host can run several workers, one per `AddWorker<TManifest>()`, each on a distinct namespace, and the replicas of a service run the same namespace names.
  *Reason:* namespace identity = deployment unit, not tenant marker.
- **Workers only claim within their own namespace.**
  *Reason:* blast-radius firewall, a bug cannot escape its namespace; cross-namespace enqueue allowed, cross-namespace claim impossible by index seek.
- **One `WorkerRuntime` per `AddWorker(...)`; enqueue-only hosts register nothing.**
  A process running several `AddWorker(...)` calls fans out one claimer, executor set, finalizer, and heartbeat per namespace.
  An enqueue-only frontend declares no worker and writes no catalog rows; a generated call carries the `(namespace, jobName)` its project declares at compile time, and the insert resolves it to ids via SQL JOIN.
  *Reason:* routing lives in the database, so worker-hosted and enqueue-only deployments share one enqueue code path and a frontend can enqueue for a namespace it never claims.
- **A container may run a manifest under another name, once.**
  `OverrideNamespace<TManifest>(name)`, keyed by the manifest's type, moves its worker, generated calls and inputs to `name` in that container, whichever call comes first; a container routes by every manifest the process has loaded, its workers and overrides under the names it gives them.
  *Reason:* tests that share a schema need a namespace per test, and one public form serves them and the applications that run a copy of their jobs.
- **Tenant is validated identity, not an isolation primitive.**
  The catalog is global per store; enqueue validates and stamps it, children inherit it, and suspension is admission control only.
  No tenant-aware claim fairness, per-tenant limits, data security, or failure domain; that isolation = application enforcement + separate deployments.
  *Reason:* an audit/query scope is a cheap nullable column; fairness would widen every hot index.
- **System jobs are namespace-local.**
  `sys.alerts`/`sys.retention`/`sys.outbox` live in the target's own namespace, and so does each recovery pass.
  *Reason:* a global namespace would violate the firewall.

### Behavior

- **A step retries through its job.**
  `MaxAttempts` is the job's cap, and a step body that throws fails the attempt; `Reschedule`/`Suspend`/`Pause` never consume the budget, and a step counts no attempts of its own.
  *Reason:* one retry model, and a wait inside a step body resumes without spending anything.
- **Strict priority ordering** in the claim path; no aging, no weighted fairness; within a priority and next-run time the claim breaks ties by job id, which promises no enqueue order; concurrent claims promise no global FIFO; strict per-key order is a lane.
  *Reason:* predictable semantics; fairness = separate namespaces.
- **`ConcurrencyKey` is execution-time admission (at most `ConcurrencyLimit` per key, 1 by default), not rate limiting or ordering.**
  Enforced by a lock taken after claim; losers bounce budget-neutrally.
  *Reason:* claim-time gating collapsed namespace claim throughput under a hot-key backlog (~20/s vs 500-2,500/s exec-time).
- **Delayed enqueue: relative delay is DB-clock; absolute is the only caller-instant path.**
  The two are mutually exclusive: `ScheduleAsync(input, TimeSpan)` is the first, `ScheduleAsync(input, DateTimeOffset)` the second.
  *Reason:* an enqueue-only frontend must not silently depend on its own clock.
- **Recurring schedules default to `PerOccurrence`**, creating one root job per admitted occurrence with its own state, retries, and retention, while `Permanent` is the single-slot opt-in per `(namespace, definition)` carrying many `schedules` rows where due schedules coalesce into one admitted firing; cursors are computed in C# by the admitter and applied in SQL, and a permanent job sits Idle until a firing is admitted.
  *Reason:* independent isolation, retries, deadlines, and retention are safer defaults for most scheduled work, while `Permanent` remains available for stateful synchronization jobs with no per-firing row inflation.
- **A schedule's cursor is its own row.**
  `schedules` holds the declaration and operator lifecycle; `schedules_state` holds only the cursor, keyed alike and written with it wherever a schedule is created, edited, or deleted.
  A fire advances the cursor alone, refused when the schedule's version moved since the fire was planned.
  An orphaned or retired schedule has a NULL cursor.
  *Reason:* the per-occurrence write is the hot one, and the narrow row keeps it off the declaration and its version.
- **Calendar bindings resolve by name at every evaluation, to the catalog only.**
  A schedule stores the names it binds and nothing about where they resolved; the admitter and a preview resolve a name to the namespace's current catalog family, else `sys`'s, and a publication retimes its bound schedules explicitly.
  *Reason:* a published version is the same on every worker, so two healthy workers on different builds compute the same occurrences under one name, and a publication moves the same schedules whichever host runs it.
- **Misfire is a per-schedule strategy.**
  `CatchUpOnce` (default), or `Skip`, `CatchUpLatest`, or `CatchUpAll`.
  *Reason:* a missed run is work the application still expects, and one coalesced firing for each schedule bounds the burst after downtime; skipping, and replaying a backlog with `CatchUpAll`, are named by the schedule that wants them.
- **`jobs.event_recording_code` is a per-job snapshot** copied from the definition at enqueue; unset defaults to `Audit`.
  *Reason:* hot-path read with no join.
- **A step's status says how it failed.**
  `Failed` means an at-most-once body threw or was refused before it ran, and `Interrupted` that an at-most-once step was re-entered before it completed; `steps.failure_message` holds the prose, and the event reason codes stay on events.
  *Reason:* a step fails in only these ways, and `failure_message` tells a body that was refused from one that threw, so a separate failure code would add nothing.
- **`EventRecording=Failures` is the leanest level.**
  It records the failed, orphaned, and terminal attempts and the recovery success, a job freed from a stranded lane, under an enabled alert profile a one-shot's success past its first attempt, which resolves the incident a restart left open, a caller's control of the job (pause, resume, restart, reschedule, priority change, input update, cancel), and a schedule's pause, pause end, manual trigger, or failing evaluation; every other per-job event is `Audit`'s.
  Id 0 is `Unspecified`, which no definition declares and no override sets.
  *Reason:* every level records what automatic alerts read, so no recording gate needs an alert exception for failures; the system jobs run at `Failures` to keep idle ticks out of `events`.
- **`Job.Status = Failed` is terminal.**
  Non-terminal failures stay `Ready` with `NextRunAtUtc` advanced.
  *Reason:* terminal is terminal.
- **A claim starts its jobs and writes no event.**
  The claim moves each row `Ready → Executing` under the lease; no status sits between claimed and running, and the `jobs_state` row is the attempt in flight.
  *Reason:* a separate start cost one commit per job, and the window it made visible lasted milliseconds; a started event cost most of a SQL Server claim, waiting on the events table's last-page latch, and told nothing the finished event does not.
- **One execution path, no profile.**
  A worker claims a row for every free executor.
  Every completion commits in a database transaction, in one batch the finalizer writes in one call whatever its shape, and a drain lands every completion the executors produced; there is no relaxed-durability mode.
  *Reason:* a terminal result never reverts after an unclean shutdown, which is the point of a durable ledger; a group-committed profile bought throughput by giving that up, and a buffered profile bought a visible claimed state at the price of a commit per job.
- **A handler write lands only under its attempt's fence.**
  Every durable write through `JobContext` carries the job, execution number, and worker, and commits only while `jobs_state` still shows that execution Executing, checked under a row lock in the writing transaction; a refused attempt stops as a lost lease does, with no completion and no retry charged.
  Operator verbs are another authority and take no fence.
  *Reason:* a worker learns of a lost lease only on its next heartbeat, and a handler still writing in that gap overwrote the next execution's checkpoints and steps, which the completion's ownership check alone could not prevent.
  See [execution fence](./sql-internals.md#execution-fence).
- **Pause is sticky.**
  No `PauseUntilUtc`, no auto-resume sweep.
  *Reason:* bounded pause is composable by the caller.
- **Backoff is one expression column** (`backoff`, e.g. `"1m..8h x2 ~10%"`, with override/effective pair).
  *Reason:* the attribute is authored as a single DSL string, so storing parsed knobs was lossy and unfaithful; the shared parser validates at compile time and at override write, and SQL never computes with it.
- **Crash recovery rides the heartbeat, not a job.**
  The heartbeat call that finds the namespace's `recovery_due_at_utc` passed moves it one lease on in the same statement, and that worker runs the pass beside its heartbeat.
  *Reason:* a recovery job could be stranded by the crash it exists to repair, which needed a monitor and a repair routine of its own; the heartbeat runs on every worker anyway, so the gate costs no statement, nothing can strand it, and a worker whose executors are all busy still sweeps.
  The interval is the lease because a lapsed lease is what a pass reclaims.
- **System jobs are alerted like any job.**
  `sys.retention` failures project alerts at `Critical` (`AlertProfile = Critical`) to the implicit `default` log channel unless overridden.
  *Reason:* maintenance failures ride the same alert substrate they maintain.

### Storage and naming

- **The migration history is frozen from 1.0.0.**
  Every schema change is an additive `M{datetime}_{name}` migration (new columns, tables, routine and view bodies): no renames, drops, retypes, or renumbered code values, and the baseline is never re-cut: the repository's tool refuses `schema reset`, and `schema add --force` on a released migration's name.
  *Reason:* closing the stored, physical, and numeric vocabulary together is the 1.0 promise, and a migration a deployed database has run is history that cannot be folded away.
  The [freeze policy](./compatibility-and-support.md#freeze-policy) tables what a 1.x release may and may not change.
- **Tag ownership is exact attachment.**
  A tag's entity pair (`entity_code`, `entity_id`) identifies the exact target to which searchable metadata is attached.
  Tags do not inherit, fall back, propagate, or participate in precedence resolution.
  *Reason:* a searchable annotation must never acquire configuration precedence semantics.
- **Database schema is an install-time option per deployment**, default `acta`.
  SQLite has no schemas, so there the schema is the prefix of every table, index and view name (`acta_jobs`), and statements name them in `main` (`main.acta_jobs`).
  *Reason:* co-deployment per DB without dynamic routing, and on SQLite, Acta's names kept apart from the application's in a shared file.
- **The first committed deploy adds a ledger's row; no migration does.**
  The migrations, the schema script, and `{Provider}Migrations.ApplyAsync` leave `ledgers` empty, and the first `jobs deploy`, `jobs migrate`, or start under `MigrateOnStartup` that commits adds the row under the ledger lock ([Ledger lock](./sql-internals.md#ledger-lock)).
  *Reason:* a database is often copied once it is migrated, as a template, and a row added by a migration would pass into every copy; a deploy is the first act that is one database's own, so each copy takes the name its own host configures.
- **A ledger's name is its whole identity.**
  The `ledgers` row holds no ref of its own and no aliases, and a name is written once and never changed.
  *Reason:* every address Acta hands out carries the name and a host is configured with it, so a second identity would be one more value to keep in step; a short permanent name is what a person types and what a host's configuration holds.
- **Identifier convention:** plural, prefix-free, underscore-free tables; `lower_snake_case` columns; `ix_`/`ux_`/`pk_`/`ck_`/`fk_` prefixes, and `df_` on a SQL Server column default; every persisted name explicit on its attribute; no quoted identifiers; CLR entities keep domain names (`Job*`).
  *Reason:* unquoted names work on every target DB and survive convention renames.
- **Varchar sizes come from a fixed ladder:** 16, 32, 64, 128, 256, 512, 1024, max.
  *Reason:* SHA-256/512 hex fit natively; no bespoke widths.
- **All datetime columns are UTC** with a `Utc` suffix, in the provider's own instant type: `datetime2(3)` on SQL Server, except `retention_until_utc`, kept to the whole second ([sql-internals](./sql-internals.md#job-and-event-ids)), `timestamptz` on PostgreSQL, and integer milliseconds on SQLite.
  *Reason:* one zone, self-describing names.
- **Identifier shapes: strict code/catalog name, relaxed data/durable name, key, display text.**
  Code and catalog identifiers (namespace, definition, payload format, rate meter, calendar, alert channel, ledger name) are strict ASCII dotted kebab (`[a-z][a-z0-9-]*` segments, no trailing `-`), trimmed and lowercased on input, so namespaces map directly to valid C# identifiers and catalogs survive any collation.
  Runtime data names and handler durable names (steps, variables, signals, timers, child names, lanes, tenants, schedules, tags) relax segment grammar to `[a-z0-9][a-z0-9_-]*` without leading/trailing `-` or `_` (still trimmed/lowercased ASCII, max 128 chars, `sys`/`sys.` reserved, no `/` or `@`) so external numeric IDs and snake-cased identifiers fit naturally without synthetic prefixes.
  A key (idempotency, concurrency, lock, alert deduplication, correlation) is any text, as a person's name is: trimmed of surrounding whitespace, then kept as given, case, inner spaces and form included, and compared exactly, with only a control character and an unpaired surrogate refused (a key is printed as it is, and no database text column holds a NUL or half a pair on every provider); on SQL Server the key columns are `nvarchar` with a binary collation (`DbColumn(CaseExact = true)`).
  Display text is Unicode within a cap and never compared.
  *Reason:* Acta-owned identifiers survive every collation, terminal, and URL, while user/external data names fit naturally and caller keys are never altered, in any script.
- **Stored names are a protocol.**
  Internal ids identify storage rows.
  Public references identify durable entities.
  Stored coordination keys must not depend on physical storage identities.
  No name or key the engine stores with a job holds a numeric id, no ref Acta stores carries a ledger address (`NamedLedgerStoresBareRefsSpec`), and each form is pinned by a golden test and never changes after 1.0: a child's latch is `sys.child.{uuid}`; a group wait's deadline is `sys.wait-group.{hash}` over the distinct child refs in ordinal order, each as its 32 hex digits followed by `.`; a map child is `{group}/{key}` when the key's invariant text is a name-safe tail that fits, else `{group}/{hash}` of that text; a per-occurrence root's key is `sys.occurrence.{hash}.{instant}` over `{job}/{schedule}`; a manually triggered root's key is `sys.manual.{firing}`; an automatic alert's key is `auto:job_{uuid}:{kind}:{reason}`, with `none` for an event that records no reason.
  A `{uuid}` or `{firing}` is the id's 32 lowercase hex digits, `{hash}` the first 16 bytes of SHA-256 over UTF-8 as 32 lowercase hex, `{instant}` the occurrence in UTC as ISO 8601 with seven decimals (`2026-11-26T02:00:00.0000000Z`), `{kind}` the alert kind's code and `{reason}` the event's reason; the names and discriminators a form joins with `/` are canonical and hold no `/`.
  The alert projector's `alerts-skip-{event id}` records keep a numeric id, since they do not move with a job.
  *Reason:* a job and its children can then move to another database with every stored text unchanged, a form that changed would leave stored rows under names nothing reads, and naming a ledger needs no data fix.
- **Three text tiers via `DbKind`:** `AsciiString`, `UnicodeString` (cold/mid tables, and the key columns), `BinaryPayload`; never `jsonb`.
  *Reason:* hot tables stay narrow; a key is the caller's own text, in any script; validation lives at the application boundary.
- **SQLite tables are `STRICT` and keep `AUTOINCREMENT`.**
  *Reason:* the file enforces the declared types, as the servers do, and a rowid is never reused.
- **Optimistic-concurrency token is a `version` column**, manually incremented; no `rowversion`, no `xmin`.
  It is 64-bit on every table that carries one, and `long` in the API; a calendar's `version` numbers its family and is no token.
  *Reason:* uniform across providers and operator-observable.
- **Server-side defaults via `DbColumn.Default`** for audit timestamps and version columns.
  *Reason:* the DB clock is authoritative for "when was this row written"; no NTP-drift hazard.
- **The audit table (`JobEvent`) carries no enforced FKs** to retention-deletable rows; it denormalizes identifying facts at INSERT.
  *Reason:* an FK to a purgeable row collapses the analytics window.

### Codes

- **Every persisted code family is a byte-backed BCL enum + source-generated `<Name>Extensions`.**
  SQL Server stores it as `tinyint`; PostgreSQL uses `smallint`; SQLite uses `INTEGER`.
  *Reason:* one byte of logical identity is sufficient for every catalogue, including events and reasons.
- **A numeric code is identified by `(code family, id)`.**
  IDs are stable only within their family; enum members carry programmatic meaning and textual codes carry operator-facing meaning.
  *Reason:* compact persistence must not become an encoded semantic language.
- **A family's `code_kind` is the enum name in kebab** (with `EventCode` keeping `Code`, and `EntityKind` mapping `entity`), declared explicitly via `[CodeKind("kebab-name")]`: `TenantRequirement` is `tenant-requirement`.
  *Reason:* a family has one name on every surface, and renaming a C# enum must not silently rename an operator-facing discriminator.
- **Id `0` is `unspecified` in every family.**
  Acta never stores it: a door that would store it refuses it, and where a value is optional, as in a definition override or a schedule's expire action, it says nothing and `NULL` is stored.
  An id this build does not know reads back as it: `FromId`, textual and JSON conversion read such an id as the id-0 member; the SQL compares exact ids, so an older worker's claim, retention, and delivery queries pass over a value it does not know.
  A value that changes engine behaviour ships readers first and writers a release later.
  Retired ids and text codes are never reused, and `255` is never assigned.
  *Reason:* a row a newer build wrote must read back on an older one during a rolling deploy, and a zero that is a real value makes every unknown id read as that value.
- **A status family uses the lifecycle ids.**
  Below `100` the thing is live or waiting, a schedule that is failing and retried and an outbox row held for an operator among them; `100` is normal success, and a family's other successes follow it; `150` is controlled completion; `200` is failure or death; `220` cancellation; `230` interruption; `240` retirement.
  The same word has the same id in every status family: `pending` is `10` and `failed` is `200` wherever they appear.
  *Reason:* a raw value in a row says what kind of state it is, and one state reads the same in every table.
- **A kind or policy family is spaced by ten from `10`.**
  Its default comes first, except where an off or lesser value does: `none` before `on-failure`, `failures` before `audit`.
  `JobPriority` alone keeps wider bands, `10`, `50`, `70`, `90` and `100`, in its order.
  *Reason:* the value a reader meets most has the first id.
- **A catalogue family, `EventCode` or `EntityKind`, is one run from `1`.**
  It was sorted by code at the 1.0 freeze, a new member takes the highest id plus one, and the enum file stays in code order.
  The id of a removed code stays in the run unused.
  *Reason:* a catalogue has no lifecycle for an id to show, blocks per subject fill unevenly, and the next id needs no judgment.
- **Three families are ordered and may be compared: `JobPriority`, `AlertSeverity` and `CheckpointKind`.**
  A claim reads the highest priority first, an alert filter takes a severity floor, and checkpoints list in kind order.
  Every other family is read by member: no ordering, division, or range predicate over its ids.
  *Reason:* where order is not the family's meaning, an id that sorts is an accident a later member breaks.
- **An event is `<subject>.<past participle of its operation's verb>`, and one event means one thing.**
  `UpdateJobInput` writes `job.input-updated`, and a durable sleep is `job.slept`, not a `job.suspended` whose details say otherwise.
  *Reason:* a timeline is read by its codes.
- **`skip` means an occurrence is not fired; `continue` and `pause` say what a schedule does after one.**
  A misfire, a full schedule, an expiry and a calendar publication all use these words.
  *Reason:* one outcome has one word wherever a schedule decides it.
- **A code names what a user made or waits on, never the mechanism behind it:** `child`, not `child-latch`.
  *Reason:* the mechanism may change; what the user wrote does not.
- **No `codes` table, no generated per-table views, and no value-list CHECK on a code column but a job priority.**
  The full decode surface is `code-families.md`; SQL operators get curated `_view` surfaces with generated name-only `CASE` decodes for common workflow fields.
  *Reason:* one C# code truth without a sync table, and a new value changes no table, only the views that decode it.
- **A job priority is the one code a CHECK holds to its values:** `ck_jobs_state_priority_band`, and the default and the override on `definitions`.
  The codes read like a scale from 0 to 100, but the claim seeks the five bands by name, so a hand-written `60` would be stored and never claimed, with no error anywhere.
  *Reason:* a new band already ships a migration that teaches the claim to seek it, and that migration changes the checks.
- **`JobPayloadFormat` is the one exception, at `0` and at `255`.**
  Its `0` means no payload, `1..127` is framework-owned, and `128..255` is consumer-owned.
  *Reason:* payload formats are an extensible registry rather than a closed catalogue.

### Packages

- **Packages:** `Acta` (the SDK, the operations, the engine, and database access), the providers, `Acta.AspNetCore`, `Acta.Dashboard`, `Acta.EntityFrameworkCore`, and `Acta.Testing`.
  *Reason:* the public-API contract test is the boundary between what a consumer may use and what stays internal, so a second assembly for the engine bought nothing, and one folder per slice is the point: an operation's public types, handler, and SQL read together.
- **Relational-provider baseline.**
  SQL Server, PostgreSQL, and SQLite ship side-by-side against one provider-neutral entity model.
  *Reason:* shipping distributed and embedded providers in lockstep prevents single-provider assumptions.
- **No in-memory provider.**
  *Reason:* it would pass tests the real providers fail.
- **Visibility default is `internal sealed`**; a type is public only when it is part of the consumer surface.
  *Reason:* the API boundary is grep-checkable, and `PublicApiContractTests` pins it.

### Structure

The terms for internal structure; where each piece lives is [source layout](../CONTRIBUTING.md#source-layout).

- **Operation:** one thing a caller or the engine can do, in one folder, `Operations/<Group>/<Operation>/`: its public types, its command or query, its handler, its row, and its SQL per dialect.
  The same `VerbNoun` names the folder, the SQL stem, and the facade method.
  *Reason:* one place to read an operation whole, in every dialect.
- **Group:** the operations of one subject (Jobs, Schedules, Alerts, ...), with one hand-written facade of one line per operation and the types the group shares.
  There is no mediator and no layer between facade and handler.
  *Reason:* a group is a folder, not a boundary; its handlers call what they need directly.
- **Engine:** `src/Acta/Engine/` runs jobs (workers, execution, recovery, retention, alert projection and delivery, the outbox relay, the catalog deploy) and composes operations by calling their handlers.
  No operation references the engine.
  *Reason:* the dependency points one way, so an operation reads on its own.
- **Adapter:** a project that connects an external technology: the providers, `Acta.AspNetCore`, `Acta.Dashboard`, `Acta.EntityFrameworkCore`, `Acta.Testing`.
- **Manifest:** the generated per-namespace type of job descriptors and call factories (`{Namespace}Jobs : IJobManifest`, such as `ShippingJobs`).
  The word is reserved for that.
- **Public facade:** the consumer surface (`IJobs` and friends), deliberately simpler than the internal structure; the public API never mirrors the folder tree.
- **Tags follow the shared-substrate model:** each target's owner owns its tag rows by scope, the physical `tags` table is one partitioned substrate, and every write goes through the Tags group's SQL under the ownership map.
  There is no tag-metadata API in front of it.
  *Reason:* tags span tenants, namespaces, definitions, and jobs; a boundary around a table all four join would be theatre.

### Provider contract

- **Provider conformance is one shared spec suite** all three relational providers gate on.
  `Acta.Postgres` also runs on CockroachDB and YugabyteDB through one common PostgreSQL SQL subset detected at connection open with no separate registration, verified locally with the PostgreSQL conformance suite on one node and 3-node cluster failover checks per release ([compatibility and support](./compatibility-and-support.md)).
  *Reason:* one definition of "provider-compliant" without forking per-server SQL dialects.
- **All hot-path writes are semantic operations** whose provider SQL writes the `JobEvent` in the same transaction.
  *Reason:* one round-trip; audit and state are atomic.
- **SQL sits beside its operation:** `src/Acta/Operations/{Group}/{Operation}/` holds that operation's file for every dialect (`X.pg.sql`, `X.mssql.sql`, `X.sqlite.sql`), the schema bootstrap's included, and the operator views sit in `Schema/Views/`.
  *Reason:* the SQL tree is public-facing in a product whose pitch is inspectable SQL; one folder per operation shows every dialect of it side by side.
- **Core behavior is implemented once in `Acta`.**
  Each operation's handler owns command building and mapping; providers own only dialects, executable SQL, and bulk binds, with no per-provider handlers.
  Statically gated by `ArchitectureBoundaryTests`, and `OperationLayoutTests` keeps each operation's SQL beside its handler, in all three dialects.
  *Reason:* one implementation of provider-independent policy, with SQL and dialects the only provider-specific surface.
- **No production raw-session API crosses into feature behavior.**
  `Acta.Testing` owns the test query DSL and raw ADO helpers.
  *Reason:* ad-hoc product writes would bypass operation-owned invariants.
- **A lane runs its members in position order.**
  An enqueue takes the lane's next position, `lanes.last_position`, in the statement that locks the lane row, and holds the lock to commit, so a second session's enqueue into the lane takes a higher position.
  A job keeps its position for life.
  Job ids promise no order here.
  Pinned by `LaneRunOrderSpec`.
  *Reason:* CockroachDB and YugabyteDB, and PostgreSQL under a cached sequence, hand out ids out of commit order.
- **An event id promises identity only.**
  The alert projector reads a namespace's events by stamp, then execution number, then id, so a job's attempts of one stamp read in the order they ran, and the id breaks a tie only between different jobs' events.
  Pinned by `AlertsProjectionSpec`.
  *Reason:* a distributed database hands out event ids in no write order, and with no rule reading one, any unique allocator serves.
- **A 32-bit id is a catalog row's.**
  `namespaces`, `definitions`, `schedules`, `calendars`, `tenants`, and `workers` take their ids from a plain sequence that promises no order, and `ledgers` holds one row, whose id is always 1.
  *Reason:* catalog rows are few, and no rule reads the order their ids were given in.

### Handler contract

- **Two handler attributes and two invocation modes.**
  `[Job]` and `[Schedule]` (namespace declared once per project by `[assembly: JobNamespace]`, or per class by `[JobNamespace]`, which gives the class's jobs a manifest of their own; steps have no attribute); callers use `EnqueueAsync` or `ScheduleAsync`, follow the answered `JobHandle` with `WaitAsync`, or do both in one `CallAsync`.
  *Reason:* the declarative surface stays small.
- **The handler-contract specification lives in [the handler contract](./developer-guide.md#handler-contract)**: shapes, placement, payload inference, exception semantics, diagnostics.
  *Reason:* one decision record per seam.

### Tooling

- **Two source-gen surfaces.**
  `Acta.Generators` (Roslyn, compile-time dispatch + persistence) and `tools/Acta.Emit` (CLI, committed artifacts), split by output kind.
  *Reason:* Roslyn can't emit committed files; the CLI can't emit C# the compilation depends on.
- **Generated artifacts are committed**, drift-gated by `Acta.Emit check` in CI.
  *Reason:* reviewers see the schema delta alongside the source change.
- **`tools/Acta.Verify` is the release evidence suite.**
  One headless command creates disposable databases, runs the written scenario files on every provider, checks each trial's ledger against `certify.sql`, and writes an evidence bundle; a release publishes its report as [`benchmark.md`](./reference/benchmark.md).
  *Reason:* a release's safety, liveness, and capacity claims come from one reproducible run against the release's commit, and `acta-verify compare` holds each release to the previous one's bundle.
- **Satellite DI entry points are named for the type they extend**: `{Provider}ActaExtensions`, `ActaEndpointRouteBuilderExtensions`, `ActaServiceCollectionExtensions`.
  *Reason:* the filename names the extension surface, so a `ServiceCollectionExtensions` suffix on an `ActaBuilder` extension would mislead.

### AOT and SQL parameter metadata

- **The runtime requires no reflection** for discovery, invocation, entity metadata, or parameter metadata; emit tooling and tests may reflect.
  *Reason:* AOT/trim-clean by construction.
- **Parameters bind with explicit generated metadata** (`DbParameterSpec` from `ActaSchema` specs); `AddWithValue` and value-only parameter constructors are banned.
  *Reason:* driver type inference bloats the plan cache and breaks max-type round-trips.
- **SQL files carry command text only**; `{{schema}}` is the sole template substitution, except a migration's history row, whose `{{content_hash}}` takes the file's own hash.
  *Reason:* parameter metadata belongs next to the value that supplies it.

### Behavior conventions

- **Duration policy has three representations.**
  ISO 8601 in attributes/config, `TimeSpan` in C#, `int` seconds in the DB.
  *Reason:* one canonical form per layer.
- **One heartbeat rhythm:** `Advanced.HeartbeatInterval` 45s is the single setting; `Advanced.LeaseTtl` (x4, 180s) and `Advanced.WorkerDeadAfter` (x7, 315s) derive from it, and leases and worker liveness extend on one loop.
  *Reason:* one tuning constant, one mental model - and since the triple must agree across replicas with nothing able to verify that at runtime, deriving holds the ratio by construction instead of by validation.
- **`TimeProvider`, not `DateTime.UtcNow`**, for anything driving scheduling, lease, or claim correctness; carve-outs are DB-rendered defaults, the period calls of `ActaKey` that are given no instant, the clock-free wakeup hint, the deadline reads (`IsOverdue`, `TimeUntilDeadline`) of a context no worker built, the in-process wait for a rate turn, and a placeholder next run the completion overwrites in the same statement.
  *Reason:* testability and clock-source clarity.
- **Per-execution DI scope.**
  Scoped services receive fresh instances per attempt.
  *Reason:* the attempt is the unit of work.

## Invariants

1. The framework's identity does not change without an update to this document.
2. The four claims are testable: every claim about Acta in any other doc is held by a conformance test, a generated diagnostic, or a CI gate.
3. New tables and new methods carry a substrate-generality justification or are rejected.
4. The vocabulary is enforced at the analyzer level for compile-time names; documentation reviewers enforce it for prose.
5. Source code is the source of truth for everything mechanically derivable; this document captures only what isn't.
